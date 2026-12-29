using AppRefiner.Commands;
using AppRefiner.Commands.BuiltIn;
using AppRefiner.Refactors;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace AppRefiner.Services
{
    /// <summary>
    /// Contents of the "AppRefiner" menu on App Designer's menu bar. The hook DLL owns the native
    /// menu (AppRefinerHook/AppMenu.cpp); this class decides what is in it, tells the hook which
    /// items are enabled when it opens, and maps a clicked ID back to what it runs.
    /// </summary>
    public sealed class AppDesignerMenu
    {
        /// <summary>What a menu item does. Always-enabled items work even if AppRefiner is too busy to be asked.</summary>
        public sealed record MenuAction(
            Action<CommandContext> Execute,
            Func<CommandContext, bool> IsEnabled,
            bool AlwaysEnabled = false);

        // Mirrored in AppRefinerHook/Common.h
        private const int FirstId = 0x7000;
        private const int LastId = 0x7FFF;
        private const int CopyDataContents = 0x41524D43;
        private const int CopyDataStates = 0x41524D53;
        private const char FieldSeparator = '\x1F';

        private const uint WM_COPYDATA = 0x004A;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        private const string OtherCategory = "Other";

        // Submenus in display order, with mnemonics. Other categories follow Database.
        private static readonly (string Category, string Text)[] LeadingSubmenus =
        [
            ("Editor", "&Editor"),
            ("Navigate", "&Navigate"),
            ("Refactor", "&Refactor"),
            ("Project", "Pro&ject"),
            ("Database", "&Database"),
        ];

        private readonly Dictionary<int, MenuAction> actions = [];
        private int nextId = FirstId;
        private string contents = string.Empty;

        /// <summary>
        /// Rebuilds the contents. Call after commands have registered their shortcuts, then
        /// <see cref="SendContents"/> to every App Designer.
        /// </summary>
        public void Rebuild(
            CommandManager commandManager,
            IEnumerable<RefactorInfo> refactors,
            Action showCommandPalette,
            Action<RefactorInfo, ScintillaEditor> runRefactor,
            Action showAppRefinerWindow)
        {
            var submenus = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
            var plugins = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
            Entry? smartOpen = null;
            Entry? stackTrace = null;

            foreach (var (_, command) in commandManager.GetCommands())
            {
                var assembly = command.GetType().Assembly;
                string? plugin = assembly == typeof(BaseCommand).Assembly ? null : PluginName(assembly);

                var entry = new Entry(plugin == null ? command.MenuText : PluginCommandText(command, plugin), command.ShortcutText, new MenuAction(
                    context => commandManager.ExecuteCommand(command, context),
                    context => (!command.RequiresActiveEditor || context.ActiveEditor != null) && command.IsEnabled(context)));

                if (command is SmartOpenCommand) smartOpen = entry;
                else if (command is StackTraceNavigatorCommand) stackTrace = entry;
                else if (plugin != null) AddTo(plugins, plugin, entry);
                else AddTo(submenus, command.MenuCategory ?? OtherCategory, entry);
            }

            foreach (var refactor in refactors)
            {
                AddTo(submenus, "Refactor", new Entry(refactor.Name, refactor.ShortcutText, new MenuAction(
                    context => { if (context.ActiveEditor != null) runRefactor(refactor, context.ActiveEditor); },
                    context => context.ActiveEditor?.Type == EditorType.PeopleCode)));
            }

            // IDs keep counting up between rebuilds, so a click on a menu that was replaced
            // while it was open is not taken for whatever has its ID now.
            int needed = 2 + refactors.Count() + commandManager.CommandCount;
            if (nextId + needed > LastId) nextId = FirstId;
            actions.Clear();

            var output = new StringBuilder();
            WriteItem(output, 0, "Command &Palette...", "Ctrl+Shift+P",
                new MenuAction(_ => showCommandPalette(), _ => true, AlwaysEnabled: true));
            if (smartOpen != null) WriteItem(output, 0, "&Smart Open", smartOpen.Shortcut, smartOpen.Action);
            if (stackTrace != null) WriteItem(output, 0, "S&tack Trace Navigator", stackTrace.Shortcut, stackTrace.Action);
            WriteSeparator(output);

            foreach (var (category, text) in LeadingSubmenus)
            {
                if (submenus.Remove(category, out var entries)) WriteSubmenu(output, 0, text, entries);
            }
            submenus.Remove("Debug", out var debugEntries);
            foreach (var (category, entries) in submenus.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
            {
                WriteSubmenu(output, 0, Escape(category), entries);
            }
            if (plugins.Count > 0)
            {
                WriteLine(output, 'S', 0, 0, false, "Pl&ugins");
                foreach (var (plugin, entries) in plugins.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    WriteSubmenu(output, 1, Escape(plugin), entries);
                }
            }

            WriteSeparator(output);
            if (debugEntries != null) WriteSubmenu(output, 0, "De&bug", debugEntries);
            WriteItem(output, 0, "Show &AppRefiner Window", null,
                new MenuAction(_ => showAppRefinerWindow(), _ => true, AlwaysEnabled: true));

            contents = output.ToString();
        }

        /// <summary>The action for a clicked ID, or null if it belongs to a menu since replaced.</summary>
        public MenuAction? Find(int id) => actions.GetValueOrDefault(id);

        /// <summary>Sends the menu to one App Designer main window.</summary>
        public void SendContents(IntPtr mainWindow, IntPtr sender)
        {
            if (!Send(mainWindow, sender, CopyDataContents, contents))
            {
                Debug.LogWarning($"AppRefiner menu was not accepted by App Designer window 0x{mainWindow.ToInt64():X}");
            }
        }

        /// <summary>
        /// Answers the hook's query as the menu opens. App Designer's UI thread is waiting, so
        /// nothing here may query the database or show UI.
        /// </summary>
        public void SendEnabledItems(IntPtr mainWindow, IntPtr sender, CommandContext context)
        {
            var enabled = actions.Where(a => IsEnabled(a.Value, context)).Select(a => a.Key);
            Send(mainWindow, sender, CopyDataStates, string.Join(' ', enabled));
        }

        private static bool IsEnabled(MenuAction action, CommandContext context)
        {
            try
            {
                return action.IsEnabled(context);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error checking whether a menu command is enabled");
                return false;
            }
        }

        // AssemblyTitle defaults to the assembly name, and lets a plugin choose a friendlier one
        private static string PluginName(Assembly assembly)
        {
            string? title = assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title;
            return string.IsNullOrWhiteSpace(title) ? assembly.GetName().Name ?? "Unknown" : title;
        }

        // Drops a prefix that only repeats where the command is listed; any other one is kept
        private static string PluginCommandText(BaseCommand command, string plugin)
        {
            int colon = command.CommandName.IndexOf(':');
            string prefix = colon > 0 ? command.CommandName[..colon].Trim() : "";
            bool redundant = new[] { "Plugin", "Plugins", plugin }.Contains(prefix, StringComparer.OrdinalIgnoreCase);
            return redundant ? command.MenuText : command.CommandName;
        }

        private sealed record Entry(string Text, string? Shortcut, MenuAction Action);

        private static void AddTo(Dictionary<string, List<Entry>> submenus, string category, Entry entry)
        {
            if (!submenus.TryGetValue(category, out var entries)) submenus[category] = entries = [];
            entries.Add(entry);
        }

        private void WriteSubmenu(StringBuilder output, int depth, string text, List<Entry> entries)
        {
            WriteLine(output, 'S', depth, 0, false, text);
            WriteEntries(output, depth + 1, entries);
        }

        private void WriteEntries(StringBuilder output, int depth, List<Entry> entries)
        {
            foreach (var entry in entries.OrderBy(e => e.Text, StringComparer.OrdinalIgnoreCase))
            {
                WriteItem(output, depth, Escape(entry.Text), entry.Shortcut, entry.Action);
            }
        }

        private void WriteItem(StringBuilder output, int depth, string text, string? shortcut, MenuAction action)
        {
            int id = nextId++;
            actions[id] = action;
            WriteLine(output, 'I', depth, id, action.AlwaysEnabled,
                string.IsNullOrEmpty(shortcut) ? text : $"{text}\t{shortcut}");
        }

        private static void WriteSeparator(StringBuilder output) => WriteLine(output, '-', 0, 0, false, "");

        // Line format is documented at BuildPopup in AppRefinerHook/AppMenu.cpp
        private static void WriteLine(StringBuilder output, char kind, int depth, int id, bool alwaysEnabled, string text)
        {
            output.Append(kind).Append(FieldSeparator)
                .Append(depth).Append(FieldSeparator)
                .Append(id).Append(FieldSeparator)
                .Append(alwaysEnabled ? '1' : '0').Append(FieldSeparator)
                .Append(text.ReplaceLineEndings(" ").Replace(FieldSeparator, ' ')).Append('\n');
        }

        private static string Escape(string text) => text.Replace("&", "&&");

        private static bool Send(IntPtr mainWindow, IntPtr sender, int kind, string text)
        {
            IntPtr buffer = Marshal.StringToHGlobalUni(text);
            try
            {
                var data = new COPYDATASTRUCT { dwData = kind, cbData = text.Length * sizeof(char), lpData = buffer };
                IntPtr sent = SendMessageTimeout(mainWindow, WM_COPYDATA, sender, ref data, SMTO_ABORTIFHUNG, 1000, out var accepted);
                return sent != IntPtr.Zero && accepted != IntPtr.Zero;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam,
            ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);
    }
}
