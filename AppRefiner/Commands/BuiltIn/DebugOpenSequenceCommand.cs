// DEBUG-ONLY: was #if DEBUG; un-gated for release testing. See docs/debug-only-code.md.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Debug-only probe for code assist's Apply All: opens several PeopleCode events one after another
    /// (Results-list route, as apply does) and reports, after each, what every Scintilla window in App
    /// Designer shows. Built to check whether a record's PeopleCode window that's on one field's event
    /// ignores opening the same event of another field. Optionally writes a probe comment after each
    /// open, so the window is modified as it is during a real apply (discard those changes afterwards).
    /// </summary>
    public class DebugOpenSequenceCommand : BaseCommand
    {
        private const string DefaultSequence =
            "RECORD.IS_CV_AI_WRK.FIELD.IS_CV_DEL_ITEM_PB.METHOD.FieldChange; " +
            "RECORD.IS_CV_AI_WRK.FIELD.IS_CV_LOAD_PB.METHOD.FieldChange; " +
            "RECORD.IS_CV_AI_WRK.FIELD.IS_CV_LOAD_PB.METHOD.RowInit";

        private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(3);

        public override string CommandName => "Debug: Project - Open Sequence...";

        public override string CommandDescription => "Open several PeopleCode events in a row and report what each Scintilla window shows after each (tests code assist Apply All)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            var mainForm = context.MainForm;
            if (appDesigner == null) return;

            const string title = "Open Sequence";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                string? input = DebugProjectUi.Prompt(appDesigner, title,
                    "Open-target strings separated by ';', opened in order (RECORD.X.FIELD.Y.METHOD.Event).", DefaultSequence);
                if (input == null) return null;
                var targets = input.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (targets.Count == 0) return null;

                string? writeAnswer = DebugProjectUi.Prompt(appDesigner, title,
                    "Write a probe comment into the editor after each open, so the window is modified like a real apply? " +
                    "(yes / no; discard the changes in App Designer afterwards)", "no");
                if (writeAnswer == null) return null;
                bool write = writeAnswer.StartsWith("y", StringComparison.OrdinalIgnoreCase);

                string? delayAnswer = DebugProjectUi.Prompt(appDesigner, title,
                    "Milliseconds to wait between opens (0 = straight after, like Apply All):", "0");
                if (delayAnswer == null) return null;
                int delayMs = int.TryParse(delayAnswer, out int d) ? Math.Max(0, d) : 0;

                var report = new StringBuilder();
                report.AppendLine($"{targets.Count} opens, {(write ? "writing a probe comment after each" : "no writes")}, {delayMs} ms between opens");
                report.AppendLine();
                report.AppendLine("Before:");
                AppendWindows(report, appDesigner);
                report.AppendLine();

                for (int i = 0; i < targets.Count; i++)
                {
                    string target = targets[i];
                    report.AppendLine($"{i + 1}. {target}");
                    if (i > 0 && delayMs > 0) await Task.Delay(delayMs);
                    report.AppendLine($"   foreground before: {ForegroundDescription()}");

                    IntPtr showing = await OpenAndWatch(appDesigner, target, report, "");
                    if (showing == IntPtr.Zero)
                    {
                        // Same open again, now that App Designer has had seconds: timing (works now) or state (still ignored)?
                        showing = await OpenAndWatch(appDesigner, target, report, "retry: ");
                    }
                    AppendWindows(report, appDesigner, "   ");

                    if (write && showing != IntPtr.Zero && mainForm != null)
                    {
                        string result = (string)mainForm.Invoke(() => WriteProbe(appDesigner, showing, i + 1));
                        report.AppendLine($"   write: {result}");
                    }
                    report.AppendLine();
                }

                report.AppendLine("Expected caption keys are the target's values joined by '.' (\"REC.FIELD.Event\").");
                if (write) report.AppendLine("Discard the probe comments in App Designer (close without saving).");
                return report.ToString();
            });
        }

        /// <summary>Opens the target and polls for a Scintilla window captioned with it; reports one line, returns the window or zero.</summary>
        private static async Task<IntPtr> OpenAndWatch(AppDesignerProcess appDesigner, string target, StringBuilder report, string label)
        {
            string expected = ExpectedCaptionKey(target);
            var clock = Stopwatch.StartNew();
            bool sent = appDesigner.SetOpenTarget(target);
            long openMs = clock.ElapsedMilliseconds;
            long busyMs = WaitForIdle(appDesigner);

            IntPtr showing = IntPtr.Zero;
            while (clock.Elapsed < SwitchTimeout)
            {
                showing = ScintillaWindows(appDesigner).FirstOrDefault(w => CaptionKey(w.Caption) == expected).Hwnd;
                if (showing != IntPtr.Zero) break;
                await Task.Delay(100);
            }
            report.AppendLine($"   {label}SetOpenTarget {(sent ? "sent" : "FAILED")} in {openMs} ms, App Designer busy {busyMs} ms after; " +
                              (showing != IntPtr.Zero
                                  ? $"a window shows it after {clock.ElapsedMilliseconds} ms (0x{showing.ToInt64():X})"
                                  : $"NO window shows it after {clock.ElapsedMilliseconds} ms") +
                              $"; foreground now {ForegroundDescription()}");
            return showing;
        }

        private static string ForegroundDescription()
        {
            IntPtr hwnd = GetForegroundWindow();
            var text = new StringBuilder(256);
            GetWindowText(hwnd, text, text.Capacity);
            return $"0x{hwnd.ToInt64():X} \"{text}\"";
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        /// <summary>Puts a probe comment at the top of the editor's text; registers the editor first if AppRefiner isn't tracking it.</summary>
        private static string WriteProbe(AppDesignerProcess appDesigner, IntPtr hwnd, int step)
        {
            var editor = appDesigner.GetOrInitEditor(hwnd);
            string text = ScintillaManager.GetScintillaText(editor) ?? "";
            bool ok = ScintillaManager.SetScintillaText(editor, $"/* open sequence probe {step} */\r\n" + text);
            string after = ScintillaManager.GetScintillaText(editor) ?? "";
            return ok ? $"{text.Length} -> {after.Length} chars" : "SetScintillaText failed";
        }

        /// <summary>"RECORD.R.FIELD.F.METHOD.E" -> "R.F.E", which is how App Designer captions the PeopleCode window.</summary>
        private static string ExpectedCaptionKey(string target)
        {
            var parts = target.Split('.');
            return string.Join(".", parts.Where((_, index) => index % 2 == 1));
        }

        /// <summary>"R.F.E (Record PeopleCode)*" -> "R.F.E".</summary>
        private static string CaptionKey(string caption)
        {
            string key = caption.Trim().TrimEnd('*').Trim();
            int paren = key.LastIndexOf(" (", StringComparison.Ordinal);
            return paren > 0 ? key[..paren] : key;
        }

        private static void AppendWindows(StringBuilder report, AppDesignerProcess appDesigner, string indent = "  ")
        {
            var windows = ScintillaWindows(appDesigner);
            if (windows.Count == 0) report.AppendLine($"{indent}(no Scintilla windows)");
            foreach (var (hwnd, caption) in windows)
            {
                string tracked = appDesigner.Editors.TryGetValue(hwnd, out var editor)
                    ? $"tracked, cached caption \"{editor.Caption}\""
                    : "not tracked";
                report.AppendLine($"{indent}0x{hwnd.ToInt64():X} \"{caption}\" ({tracked})");
            }
        }

        private static List<(IntPtr Hwnd, string Caption)> ScintillaWindows(AppDesignerProcess appDesigner)
        {
            var found = new List<(IntPtr, string)>();
            WinApi.EnumChildWindows(appDesigner.MainWindowHandle, (hwnd, _) =>
            {
                var className = new StringBuilder(256);
                WinApi.GetClassName(hwnd, className, className.Capacity);
                if (className.ToString().StartsWith("Scintilla", StringComparison.Ordinal))
                    found.Add((hwnd, WindowHelper.GetGrandparentWindowCaption(hwnd)));
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>Waits until App Designer's main thread answers WM_NULL within 50 ms (10 s at most); returns the wait in ms.</summary>
        private static long WaitForIdle(AppDesignerProcess appDesigner)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                var ping = Stopwatch.StartNew();
                bool answered = SendMessageTimeout(appDesigner.MainWindowHandle, 0, IntPtr.Zero, IntPtr.Zero, 0x0002, 500, out _) != IntPtr.Zero;
                if (answered && ping.ElapsedMilliseconds < 50) break;
                Thread.Sleep(50);
            }
            return clock.ElapsedMilliseconds;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    }
}
