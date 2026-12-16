using AppRefiner.CodeAssist;
using AppRefiner.ProjectSync;
using PeopleCodeParser.SelfHosted.Compilation;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Runs the code assist checker (the one check_files and submit_changes will use) over every
    /// PeopleCode file in the open session, changed or not. On a freshly synced folder every file is
    /// what the database has, so any error it reports is a check that's misclassified or wrong.
    /// </summary>
    public class CheckCodeAssistFilesCommand : BaseCommand
    {
        private const string Title = "Check Code Assist Files";
        private const int ListLimit = 60;

        public override string CommandName => "Code Assist: Check All PeopleCode Files";

        public override string CommandDescription =>
            "Compile-check every PeopleCode file in the open code assist session, as the agent's checks will";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            Task.Delay(100).ContinueWith(_ =>
            {
                try
                {
                    Run(appDesigner);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, "CodeAssist: checking files failed");
                    DebugProjectUi.ShowText(appDesigner, Title, $"Couldn't check: {ex.Message}");
                }
            });
        }

        private static void Run(AppDesignerProcess appDesigner)
        {
            var target = SyncTarget.Resolve(appDesigner, out string? problem);
            if (target == null)
            {
                if (problem != null) DebugProjectUi.ShowText(appDesigner, Title, problem);
                return;
            }
            var session = CodeAssistSession.Find(target.Root);
            if (session == null)
            {
                DebugProjectUi.ShowText(appDesigner, Title, "No code assist session is open for this project. Start one first.");
                return;
            }

            var paths = Directory.EnumerateFiles(session.Root, "*.pcode", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(session.Root, f).Replace('\\', '/'))
                .Where(p => !p.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = CodeChecker.Check(session, paths);
            clock.Stop();

            var checkedFiles = result.Files.Where(f => f.Skipped == null).ToList();
            var withErrors = checkedFiles.Where(f => f.Errors > 0).ToList();
            var byCode = checkedFiles.SelectMany(f => f.Diagnostics.Where(d => !d.IsSecondary))
                .GroupBy(d => (d.Code, d.Severity))
                .OrderBy(g => g.Key.Severity).ThenByDescending(g => g.Count());

            var sb = new StringBuilder();
            sb.AppendLine($"Checked {checkedFiles.Count} file(s) in {clock.Elapsed.TotalSeconds:0.0} s" +
                          (result.TypeChecked ? "." : " WITHOUT a database: syntax and structure only."));
            sb.AppendLine($"{withErrors.Count} with errors, {checkedFiles.Sum(f => f.Errors)} errors, {checkedFiles.Sum(f => f.Warnings)} warnings.");
            sb.AppendLine("Files that match the database should have no errors: each one below is a misclassified or wrong check.");
            sb.AppendLine();
            foreach (var group in byCode)
                sb.AppendLine($"  {group.Key.Severity,-7} {group.Key.Code,-28} {group.Count()}");

            if (withErrors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Errors:");
                int shown = 0;
                foreach (var file in withErrors)
                {
                    foreach (var d in file.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsSecondary))
                    {
                        if (shown++ == ListLimit) break;
                        sb.AppendLine($"  {file.Path}:{d.Span.Start.Line + 1}  [{d.Code}] {d.Message}");
                    }
                    if (shown > ListLimit) break;
                }
                if (shown > ListLimit) sb.AppendLine($"  ... more in the debug log");
            }
            foreach (var file in withErrors)
                foreach (var d in file.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                    Debug.Log($"CodeAssist check: {file.Path}:{d.Span.Start.Line + 1} [{d.Code}] {d.Message}");

            var skipped = result.Files.Where(f => f.Skipped != null && f.Program != null).ToList();
            if (skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Not checked: {skipped.Count}");
                foreach (var f in skipped.Take(10)) sb.AppendLine($"  {f.Path}: {f.Skipped}");
            }
            DebugProjectUi.ShowText(appDesigner, Title, sb.ToString().TrimEnd());
        }
    }
}
