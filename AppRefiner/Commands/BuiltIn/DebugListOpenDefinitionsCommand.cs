// DEBUG-ONLY: was #if DEBUG; un-gated for release testing. See docs/debug-only-code.md.
using AppRefiner.LiveProject;
using System.Diagnostics;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Debug-only: lists the definitions open in App Designer's editor windows (from the hook's
    /// document walk) and whether each is in the current project. Tests ListOpenDefinitions:
    /// keys per editor type, the PeopleCode METHOD key following the event drop-down, the
    /// unsaved-edits flag, and closed windows dropping out.
    /// </summary>
    public class DebugListOpenDefinitionsCommand : BaseCommand
    {
        public override string CommandName => "Debug: List Open Definitions";

        public override string CommandDescription => "Show the definitions open in App Designer's editor windows and whether each is in the project";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            DebugProjectUi.Run(appDesigner, "Open Definitions", () => Task.FromResult<string?>(BuildReport(appDesigner)));
        }

        private static string BuildReport(AppDesignerProcess appDesigner)
        {
            var report = new StringBuilder();
            var sw = Stopwatch.StartNew();
            var open = appDesigner.GetOpenDefinitions(includeProject: true, out string? failure);
            sw.Stop();

            if (open == null) return $"Couldn't list open definitions: {failure}";
            if (open.Status != LiveProjectStatus.Ok)
                return $"Couldn't list open definitions: {open.Status}\n{open.Error}";

            // The project is optional: the walk works without one.
            var project = appDesigner.GetLiveProjectState(out string? projectFailure);
            string projectLine = project == null ? $"unavailable ({projectFailure})"
                : project.Status == LiveProjectStatus.Ok ? DebugProjectUi.ProjectName(project)
                : project.Status == LiveProjectStatus.NoProject ? "none open"
                : $"{project.Status} - {project.Error}";
            if (project?.Status != LiveProjectStatus.Ok) project = null;

            var defs = open.Definitions.Where(d => !d.IsProject).ToList();
            var projectWindows = open.Definitions.Where(d => d.IsProject).ToList();

            report.AppendLine($"Open definitions : {defs.Count}   ({sw.ElapsedMilliseconds} ms)");
            report.AppendLine($"Project          : {projectLine}");
            foreach (var p in projectWindows)
            {
                report.AppendLine($"Project window   : \"{p.Title}\"{(p.Modified ? "  [unsaved edits]" : "")}  " +
                                  $"{LiveProjectKeyText.Format(p.Keys)}");
            }
            report.AppendLine();

            if (defs.Count == 0)
            {
                report.AppendLine("No definition windows are open.");
            }

            foreach (var d in defs)
            {
                report.AppendLine($"{(d.Modified ? "*" : " ")} {LiveProjectKeyText.Format(d.Keys)}");
                report.AppendLine($"    window  : \"{d.Title}\"   {d.DocClassName}{(d.Modified ? "   [unsaved edits]" : "")}");
                if (project != null)
                {
                    var item = d.FindIn(project);
                    report.AppendLine(item == null
                        ? "    project : not in project"
                        : $"    project : {LiveProjectItemStatus.Describe(item.Status)}, {item.Attrs.Describe()}, " +
                          $"type {item.ObjectType} {item.ObjectTypeName}");
                }
            }

            if (defs.Count > 0)
            {
                report.AppendLine();
                report.AppendLine("* = unsaved edits. A PeopleCode window shows the event selected in its drop-down.");
            }

            Debug.Log($"DebugListOpenDefinitions: {defs.Count} open, project {projectLine}; " +
                      string.Join(" | ", defs.Select(d => $"{d.DocClassName} [{LiveProjectKeyText.Format(d.Keys)}]")));
            return report.ToString();
        }
    }
}
