#if DEBUG
using AppRefiner.Database;
using AppRefiner.Dialogs;
using AppRefiner.LiveProject;
using System.Diagnostics;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Debug-only: reads the open project's live (in-memory) items from the hook DLL and
    /// shows them in a dismissable text view.
    /// </summary>
    public class DebugListProjectItemsCommand : BaseCommand
    {
        public override string CommandName => "Debug: List Project Items";

        public override string CommandDescription => "Show the items in App Designer's current project, including unsaved changes";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                LiveProjectState? state = appDesigner.GetLiveProjectState(out string? failure);
                sw.Stop();

                string text = state == null
                    ? $"Request failed: {failure}"
                    : Format(state, sw.Elapsed);
                Debug.Log($"DebugListProjectItems: {(state == null ? failure : $"{state.Status}, {state.Items.Count} items")} in {sw.ElapsedMilliseconds} ms");

                Task.Delay(100).ContinueWith(_ =>
                {
                    var mainHandle = Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
                    var handleWrapper = new WindowWrapper(mainHandle);
                    new TextViewDialog(text, "Project Items (live)", mainHandle).ShowDialog(handleWrapper);
                });
            });
        }

        private static string Format(LiveProjectState state, TimeSpan elapsed)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Project : {(state.Name.Length == 0 ? "(new, never saved)" : state.Name)}");
            sb.AppendLine($"Status  : {state.Status}{(state.Error.Length > 0 ? $" - {state.Error}" : "")}");
            sb.AppendLine($"Items   : {state.Items.Count}   (read in {elapsed.TotalMilliseconds:F1} ms)");
            sb.AppendLine($"Build   : {state.DescribeEnvironment()}");

            if (state.Status != LiveProjectStatus.Ok) return sb.ToString();

            // Items arrive in App Designer's tree order, which is already sorted by object type.
            // Status isn't filtered yet: its meaning is still being worked out, so show it raw.
            foreach (var group in state.Items.GroupBy(i => i.ObjectType))
            {
                sb.AppendLine();
                string typeName = group.First().ObjectTypeName;
                string heading = typeName.Length > 0 ? $"{typeName} ({group.Key})" : $"Type {group.Key}";
                sb.AppendLine($"== {heading}: {group.Count()} ==");

                foreach (var item in group)
                {
                    string keys = string.Join("  ", item.Keys.Select(k => $"{ClassName(k.ClassId)}={k.Value}"));
                    sb.AppendLine($"  {keys}   [status {item.Status}]");
                }
            }
            return sb.ToString();
        }

        private static string ClassName(int classId) =>
            Enum.IsDefined(typeof(PSCLASSID), classId) ? ((PSCLASSID)classId).ToString() : $"#{classId}";
    }
}
#endif
