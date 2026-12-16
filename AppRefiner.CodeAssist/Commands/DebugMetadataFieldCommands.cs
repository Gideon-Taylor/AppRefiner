// DEBUG-ONLY: un-gated for release testing. See docs/debug-only-code.md.
using AppRefiner.Database;
using AppRefiner.Database.SqlProxy;
using AppRefiner.Metadata;
using System.Diagnostics;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Shared plumbing for the %Metadata debug commands: run a program built from
    /// <see cref="MetadataTemplates"/> inside App Designer through the SQL proxy, then report.
    /// </summary>
    internal static class DebugMetadataUi
    {
        /// <summary>The throwaway field the create/delete commands work on.</summary>
        public const string TestField = "ZZ_AR_TEST4";

        public static SqlProxy? GetProxy(AppDesignerProcess appDesigner, out string failure) =>
            MetadataRunner.GetProxy(appDesigner, out failure);

        /// <summary>Runs <paramref name="program"/> with commit-on-OK and returns a report.</summary>
        public static string Run(AppDesignerProcess appDesigner, string title, string program)
        {
            var proxy = GetProxy(appDesigner, out string failure);
            if (proxy == null) return failure;

            var sw = Stopwatch.StartNew();
            PeopleCodeRunResult result = proxy.ExecPeopleCode(program, PeopleCodeRunFlags.CommitOnOk);
            sw.Stop();
            Debug.Log($"{title}: status={result.Status} stage={result.Stage} evalRc={result.EvalRc} " +
                      $"committed={result.Committed} in {sw.ElapsedMilliseconds} ms");
            return Format(result, sw.Elapsed, program);
        }

        private static string Format(PeopleCodeRunResult r, TimeSpan elapsed, string program)
        {
            var sb = new StringBuilder();
            string outcome = r.ResultIsOk ? "PASSED" : "FAILED";
            string tran = r.WasCommitted ? "committed" : r.WasRolledBack ? "rolled back" : "no commit/rollback";
            sb.AppendLine($"Outcome : {outcome} ({tran})");
            sb.AppendLine($"Status  : {r.Status}, stage {r.Stage}, evalRc {r.EvalRc}, {elapsed.TotalMilliseconds:F0} ms");
            if (r.Message.Length > 0) sb.AppendLine($"Message : {r.Message}");
            sb.AppendLine();
            if (r.ResultText.Length > 0)
            {
                sb.AppendLine("&result:");
                sb.AppendLine(r.ResultText.Replace("\n", Environment.NewLine));
            }
            if (r.Stage == PeopleCodeRunStage.Compile)
            {
                // Compile errors carry an offset into the program text; show it numbered.
                sb.AppendLine();
                sb.AppendLine("Program:");
                var lines = program.Replace("\r\n", "\n").Split('\n');
                for (int i = 0; i < lines.Length; i++) sb.AppendLine($"{i + 1,4}  {lines[i]}");
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Debug: creates <see cref="DebugMetadataUi.TestField"/> through %Metadata inside App Designer and
    /// exercises every field template (create, read, update, labels, expected errors). Commits only if
    /// every step behaved as expected; otherwise everything is rolled back.
    /// </summary>
    public class DebugMetadataCreateTestFieldCommand : BaseCommand
    {
        public override string CommandName => "Debug: Metadata - Create Test Field";

        public override string CommandDescription =>
            $"Create {DebugMetadataUi.TestField} via %Metadata in App Designer and exercise the field templates";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Metadata - Create Test Field";
            DebugProjectUi.Run(appDesigner, title, () => Task.Run<string?>(() =>
                DebugMetadataUi.Run(appDesigner, title, BuildProgram(DebugMetadataUi.TestField))));
        }

        /// <summary>Same sequence as the live PcRun verification of the templates (2026-12-09).</summary>
        internal static string BuildProgram(string field)
        {
            string f = MetadataTemplates.Str(field);
            string alt = MetadataTemplates.Str(field + "_ALT");
            string tmp = MetadataTemplates.Str(field + "_TMP");

            var script = new MetadataTemplates.ScriptBuilder()
                // Number, 4 integer + 2 decimal positions -> LENGTH 7 (includes the decimal point)
                .Step("CreateField", $"CreateField({f}, 2, 7, 2, \"AppRefiner template test\", {f}, \"AR Field Test\", \"Test\", 0, \"\")")
                .Step("GetField", $"GetField({f})")
                // 6.3 -> LENGTH 9
                .Step("UpdateField", $"UpdateField({f}, CreateArray(\"Length\", \"DecimalPos\", \"DescrLong\"), CreateArrayAny(9, 3, \"AppRefiner template test (updated)\"))")
                .Step("UpdateField unknown property", $"UpdateField({f}, CreateArray(\"NoSuchProp\"), CreateArrayAny(1))", expectOk: false)
                .Step("UpsertFieldLabel new default", $"UpsertFieldLabel({f}, {alt}, \"AR Field Test Alt\", \"Test Alt\", True)")
                .Step("UpsertFieldLabel existing", $"UpsertFieldLabel({f}, {f}, \"AR Field Test\", \"Test Chg\", False)")
                .Step("UpsertFieldLabel third", $"UpsertFieldLabel({f}, {tmp}, \"AR Field Test Tmp\", \"Test Tmp\", False)")
                .Step("DeleteFieldLabel", $"DeleteFieldLabel({f}, {tmp})")
                .Step("DeleteFieldLabel missing", $"DeleteFieldLabel({f}, \"NOPE\")", expectOk: false)
                .Step("CreateField duplicate", $"CreateField({f}, 0, 10, 0, \"dup\", \"X\", \"X\", \"X\", 0, \"\")", expectOk: false)
                .Step("GetField", $"GetField({f})");

            return MetadataTemplates.BuildProgram(
                new[]
                {
                    MetadataTemplates.FieldCreate, MetadataTemplates.FieldGet, MetadataTemplates.FieldUpdate,
                    MetadataTemplates.FieldLabelUpsert, MetadataTemplates.FieldLabelDelete,
                },
                script.Build());
        }
    }

    /// <summary>Debug: deletes <see cref="DebugMetadataUi.TestField"/> through %Metadata and confirms it is gone.</summary>
    public class DebugMetadataDeleteTestFieldCommand : BaseCommand
    {
        public override string CommandName => "Debug: Metadata - Delete Test Field";

        public override string CommandDescription =>
            $"Delete {DebugMetadataUi.TestField} via %Metadata in App Designer";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Metadata - Delete Test Field";
            DebugProjectUi.Run(appDesigner, title, () => Task.Run<string?>(() =>
                DebugMetadataUi.Run(appDesigner, title, BuildProgram(DebugMetadataUi.TestField))));
        }

        internal static string BuildProgram(string field)
        {
            string f = MetadataTemplates.Str(field);
            var script = new MetadataTemplates.ScriptBuilder()
                .Step("DeleteField", $"DeleteField({f})")
                .Step("GetField after delete", $"GetField({f})", expectOk: false);

            return MetadataTemplates.BuildProgram(
                new[] { MetadataTemplates.FieldDelete, MetadataTemplates.FieldGet },
                script.Build());
        }
    }
}
