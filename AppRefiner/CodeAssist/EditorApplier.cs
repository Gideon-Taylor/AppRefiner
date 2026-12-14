using AppRefiner.LiveProject;
using System.Runtime.InteropServices;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>The outcome of putting one change into App Designer.</summary>
    public sealed record ApplyResult(bool Applied, string Message)
    {
        /// <summary>The editor that holds the applied text, when it was applied.</summary>
        public ScintillaEditor? Editor { get; init; }

        public static ApplyResult Ok(string message) => new(true, message);
        public static ApplyResult Failed(string message) => new(false, message);
    }

    /// <summary>
    /// Puts an agent's version of a PeopleCode program (or SQL object, HTML, style sheet) into App Designer,
    /// unsaved: opens the program at its event (Results-list route; App Designer opens just the PeopleCode window), finds the
    /// editor, waits for App Designer to finish loading it, and writes the text and checks it stayed. The editor is left showing the applied event; the user reviews and saves as usual.
    /// Runs on AppRefiner's UI thread (editors register there), awaiting everything that talks to
    /// App Designer, so the UI stays responsive.
    /// </summary>
    public static class EditorApplier
    {
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan FindTimeout = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan QuickFindTimeout = TimeSpan.FromMilliseconds(1500);
        private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan MinimumSettle = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan VerifyDelay = TimeSpan.FromMilliseconds(600);

        /// <param name="confirmReplace">Asked when the editor holds something other than what the agent started from; true to replace it.</param>
        /// <param name="reviewed">The content the developer confirmed, when the item was planned again since; else the item's own stamp.</param>
        public static async Task<ApplyResult> ApplyAsync(CodeAssistSession session, ReviewItem item, Func<string, bool> confirmReplace, ReviewPin? reviewed = null)
        {
            reviewed ??= item.Reviewed;
            var program = item.Target;
            if (program == null || !item.CanApply) return ApplyResult.Failed("This change can't be put into App Designer.");
            var appDesigner = session.AppDesigner;

            // Still what the agent submitted (or held), and the content review showed? Review's own check may be a moment old.
            // Nothing here is serialized against the agent's writes, so it's checked again once the text is read: what goes in
            // is what was submitted and shown.
            if (SubmissionGate.RefuseUnlessSubmitted(session, item.Path, program.Display, reviewed) is { } notSubmitted) return ApplyResult.Failed(notSubmitted);
            string agentText = ProjectSync.SyncPaths.NormalizeLineEndings(ReviewPlanner.ReadText(session, item.Path));
            if (SubmissionGate.RefuseUnlessSubmitted(session, item.Path, program.Display, reviewed) is { } changedMeanwhile) return ApplyResult.Failed(changedMeanwhile);
            string baselineText = ReviewPlanner.BaselineText(session, item.Path);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Step(string what) => Debug.Log($"CodeAssist: apply {program.OpenTarget}: {clock.ElapsedMilliseconds,6} ms {what}");

            // Let App Designer finish what the last apply set off (loading, AppRefiner's restyle, SQL through the proxy)
            // before asking for more: requests pile up on its one thread otherwise, and window titles lag behind.
            Step($"start; App Designer busy for {await WaitForAppDesignerIdleAsync(appDesigner)} ms before it");

            var (editor, openError) = await OpenEditorAsync(appDesigner, program, Step);
            if (editor == null) return ApplyResult.Failed(openError + " Nothing was written.");

            // App Designer may still be loading the event's text into the editor: wait until it stops changing.
            string current = await SettledTextAsync(editor);
            Step("text settled");
            if (SwitchedAway(editor, program) is string away) return ApplyResult.Failed(away);
            Debug.Log($"CodeAssist: apply {program.OpenTarget}: editor 0x{editor.hWnd.ToInt64():X} \"{editor.Caption}\" has {current.Length} chars " +
                      $"(baseline {baselineText.Length}, agent {agentText.Length})");
            // SQL files are synced formatted, and the editor shows the database's layout (or formats it, with Format SQL on): compare ignoring layout.
            bool sql = program is TextDefinition { IsSql: true };
            if (Same(current, agentText, sql))
                return ApplyResult.Ok("App Designer already has this version.") with { Editor = editor };
            if (!Same(current, baselineText, sql))
            {
                string question =
                    $"{program.Display} in App Designer isn't what the agent started from: it was edited there, or saved by " +
                    "someone since the sync. Replace it with the agent's version? (Nothing is saved either way.)";
                if (!confirmReplace(question)) return ApplyResult.Failed("Skipped: App Designer's version was kept.");
            }

            // What it held before, for the applied-lines highlight (CodeAssistAppliedStyler).
            string key = ScintillaEditor.CodeAssistKey(editor.Caption);
            if (!editor.CodeAssistBaselines.ContainsKey(key)) editor.CodeAssistBaselines[key] = current;

            // Write, then check it's still there a moment later (once more if App Designer replaced it).
            for (int attempt = 1; ; attempt++)
            {
                if (SwitchedAway(editor, program) is string notThere) return ApplyResult.Failed(notThere);
                if (!ScintillaManager.SetScintillaText(editor, agentText))
                    return ApplyResult.Failed("Writing into the editor failed.");
                await Task.Delay(VerifyDelay);
                // Never retry into a different event: a record's PeopleCode window is shared by all its fields and events.
                if (SwitchedAway(editor, program) is string moved)
                    return ApplyResult.Failed(moved + " The agent's version may have gone into the event it was showing before: check that event in App Designer.");
                string written = ScintillaManager.GetScintillaText(editor) ?? string.Empty;
                Step($"wrote (attempt {attempt}); App Designer busy for {await WaitForAppDesignerIdleAsync(appDesigner)} ms after");
                Debug.Log($"CodeAssist: apply {program.OpenTarget}: write {attempt}, editor now has {written.Length} chars, caption \"{editor.Caption}\"");
                if (Same(written, agentText)) break;
                if (attempt == 2)
                    return ApplyResult.Failed($"The editor doesn't keep the agent's version (it has {written.Length} characters after writing). Check it in App Designer.");
            }

            ScrollToFirstChange(editor, current, agentText);
            Step("done");
            return ApplyResult.Ok($"Put into App Designer, unsaved: {program.Display}") with { Editor = editor };
        }

        /// <summary>
        /// Shows an applied change in App Designer: opens the program at its event and scrolls to the first
        /// line that differs from what the editor held before the apply (or from the sync's version).
        /// </summary>
        public static async Task<ApplyResult> ShowAsync(CodeAssistSession session, ReviewItem item)
        {
            var program = item.Target;
            if (program == null) return ApplyResult.Failed("This change isn't something App Designer can open in an editor.");
            var appDesigner = session.AppDesigner;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Step(string what) => Debug.Log($"CodeAssist: show {program.OpenTarget}: {clock.ElapsedMilliseconds,6} ms {what}");

            await WaitForAppDesignerIdleAsync(appDesigner);
            var (editor, openError) = await OpenEditorAsync(appDesigner, program, Step);
            if (editor == null) return ApplyResult.Failed(openError!);

            string current = await SettledTextAsync(editor);
            if (SwitchedAway(editor, program) is string away) return ApplyResult.Failed(away);
            string before = editor.CodeAssistBaselines.TryGetValue(ScintillaEditor.CodeAssistKey(editor.Caption), out var held)
                ? held
                : ReviewPlanner.BaselineText(session, item.Path);
            if (Same(current, before, program is TextDefinition { IsSql: true }))
                return ApplyResult.Ok($"{program.Display} is open, but doesn't have the change: it was closed without saving. Apply it again.");
            ScrollToFirstChange(editor, before, current);
            Step("done");
            return ApplyResult.Ok($"Showing {program.Display} in App Designer.");
        }

        /// <summary>Opens the program at its event and finds its editor; (editor, null) or (null, why not).</summary>
        private static async Task<(ScintillaEditor? Editor, string? Error)> OpenEditorAsync(AppDesignerProcess appDesigner, IEditorTarget program, Action<string> step)
        {
            if (await OpenAsync(appDesigner, program) is string openFailed) return (null, openFailed);
            step("opened");
            step($"App Designer busy for {await WaitForAppDesignerIdleAsync(appDesigner)} ms after opening");

            var editor = await FindEditorAsync(appDesigner, program, QuickFindTimeout);
            if (editor == null)
            {
                // After an editor in a record's PeopleCode window is written to, App Designer ignores the first open of
                // another field at the same event (the window stays put); the same open sent again switches it.
                // Seen with Debug: Project - Open Sequence; it isn't timing (a 2 s gap doesn't help) and doesn't happen without the write.
                step("window didn't switch; opening again");
                if (await OpenAsync(appDesigner, program) is string againFailed) return (null, againFailed);
                step($"opened again; App Designer busy for {await WaitForAppDesignerIdleAsync(appDesigner)} ms");
                editor = await FindEditorAsync(appDesigner, program, FindTimeout - QuickFindTimeout);
            }
            step(editor == null ? "no editor found" : $"found editor 0x{editor.hWnd.ToInt64():X}");
            return editor == null ? (null, $"Opened {program.Display}, but couldn't find its editor.") : (editor, null);
        }

        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Waits (off the UI thread) until App Designer's main thread answers a WM_NULL promptly, and
        /// returns how long it was busy in milliseconds. Gives up after <see cref="IdleTimeout"/>.
        /// </summary>
        private static Task<long> WaitForAppDesignerIdleAsync(AppDesignerProcess appDesigner) => Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            IntPtr window = appDesigner.MainWindowHandle;
            if (window == IntPtr.Zero) return 0L;
            while (clock.Elapsed < IdleTimeout)
            {
                var ping = System.Diagnostics.Stopwatch.StartNew();
                bool answered = SendMessageTimeout(window, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _) != IntPtr.Zero;
                if (answered && ping.ElapsedMilliseconds < 50) break;
                Thread.Sleep(50);
            }
            return clock.ElapsedMilliseconds;
        });

        private const uint WM_NULL = 0x0000, SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        private const int SCI_GOTOLINE = 2024, SCI_LINESONSCREEN = 2370, SCI_VISIBLEFROMDOCLINE = 2220;

        /// <summary>Caret to the first line that changed, scrolled to about a third of the way down the view.</summary>
        private static void ScrollToFirstChange(ScintillaEditor editor, string before, string after)
        {
            try
            {
                var a = before.Replace("\r\n", "\n").Split('\n');
                var b = after.Replace("\r\n", "\n").Split('\n');
                int line = 0;
                while (line < a.Length && line < b.Length && a[line].TrimEnd() == b[line].TrimEnd()) line++;
                if (line >= b.Length) line = Math.Max(0, b.Length - 1);

                editor.SendMessage(SCI_GOTOLINE, line, 0);
                int onScreen = (int)editor.SendMessage(SCI_LINESONSCREEN, 0, 0);
                int visible = (int)editor.SendMessage(SCI_VISIBLEFROMDOCLINE, line, 0);
                ScintillaManager.SetFirstVisibleLine(editor, Math.Max(0, visible - Math.Max(1, onScreen / 3)));
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: scrolling to the change failed: {ex.Message}");
            }
        }

        /// <summary>
        /// The 0-based line and column (in characters) of a 1-based character offset into LF text. Offsets outside the
        /// text clamp to its first or last character.
        /// </summary>
        public static (int Line, int Column) LineColumn(string normalisedText, int oneBasedOffset)
        {
            if (string.IsNullOrEmpty(normalisedText)) return (0, 0);
            int index = Math.Clamp(oneBasedOffset - 1, 0, normalisedText.Length - 1);
            int line = 0, lineStart = 0;
            for (int i = 0; i < index; i++)
            {
                if (normalisedText[i] == '\n') { line++; lineStart = i + 1; }
            }
            return (line, index - lineStart);
        }

        /// <summary>
        /// Where a compile error's range is in the editor: 0-based lines and byte columns (Scintilla positions are UTF-8
        /// bytes, as <see cref="ScintillaManager.GetScintillaText"/> reads them). The compiler's End is inclusive, so the
        /// end column is just past that character. An End before Start selects the Start character.
        /// </summary>
        public static (int StartLine, int StartByte, int EndLine, int EndByte) CompileErrorRange(string normalisedText, Managed.CompileError error)
        {
            string text = normalisedText ?? string.Empty;
            var lines = text.Split('\n');
            var (startLine, startColumn) = LineColumn(text, error.Start);
            var (endLine, endColumn) = LineColumn(text, Math.Max(error.Start, error.End));
            int Bytes(int line, int column)
            {
                string l = line < lines.Length ? lines[line] : string.Empty;
                return Encoding.UTF8.GetByteCount(l.AsSpan(0, Math.Min(column, l.Length)));
            }
            return (startLine, Bytes(startLine, startColumn), endLine, Bytes(endLine, endColumn + 1));
        }

        /// <summary>
        /// Selects a compile error's range in the editor, which holds <paramref name="normalisedText"/> (any line endings:
        /// lines are mapped through Scintilla), and scrolls to it.
        /// </summary>
        public static void SelectCompileError(ScintillaEditor editor, string normalisedText, Managed.CompileError error)
        {
            try
            {
                var (startLine, startByte, endLine, endByte) = CompileErrorRange(normalisedText, error);
                int start = ScintillaManager.GetLineStartIndex(editor, startLine) + startByte;
                int end = ScintillaManager.GetLineStartIndex(editor, endLine) + endByte;
                editor.SendMessage(SCI_GOTOLINE, startLine, 0);
                int onScreen = (int)editor.SendMessage(SCI_LINESONSCREEN, 0, 0);
                int visible = (int)editor.SendMessage(SCI_VISIBLEFROMDOCLINE, startLine, 0);
                ScintillaManager.SetFirstVisibleLine(editor, Math.Max(0, visible - Math.Max(1, onScreen / 3)));
                // Anchor at the end, caret at the start: the start of the error is what's kept in view.
                ScintillaManager.SetSelection(editor, end, start);
                Debug.Log($"CodeAssist: selected compile error [{error.Start},{error.End}] at {start}-{end} (line {startLine + 1})");
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: selecting the compile error failed: {ex.Message}");
            }
        }

        /// <summary>The editor's text once two reads in a row agree (App Designer has finished loading the event).</summary>
        private static async Task<string> SettledTextAsync(ScintillaEditor editor)
        {
            string last = ScintillaManager.GetScintillaText(editor) ?? string.Empty;
            var started = DateTime.UtcNow;
            while (DateTime.UtcNow - started < SettleTimeout)
            {
                await Task.Delay(250);
                string now = ScintillaManager.GetScintillaText(editor) ?? string.Empty;
                if (now == last && DateTime.UtcNow - started >= MinimumSettle) return now;
                last = now;
            }
            return last;
        }

        /// <summary>
        /// The editor showing the program, by its window's caption as it is now, else by the open
        /// definition's keys. Editor.Caption is only refreshed on focus and content events, so after
        /// App Designer switches a shared window (one per record) to another field or event it still
        /// names the previous program; the live caption is read instead and stored back.
        /// </summary>
        private static async Task<ScintillaEditor?> FindEditorAsync(AppDesignerProcess appDesigner, IEditorTarget program, TimeSpan timeout)
        {
            var started = DateTime.UtcNow;
            while (DateTime.UtcNow - started < timeout)
            {
                var editors = appDesigner.Editors.Values.Where(e => e.IsValid()).Select(e => (Editor: e, Caption: LiveCaption(e))).ToList();
                var byCaption = editors.FirstOrDefault(e => e.Caption != null && program.MatchesCaption(e.Caption));
                if (byCaption.Editor != null) return Refreshed(byCaption.Editor, byCaption.Caption!);

                var open = await Task.Run(() => appDesigner.GetOpenDefinitions(false, out _));
                var doc = open?.Definitions.FirstOrDefault(d => program.Matches(d.Keys));
                if (doc != null)
                {
                    var byTitle = editors.FirstOrDefault(e => e.Caption != null && SameCaption(e.Caption, doc.Title));
                    if (byTitle.Editor != null) return Refreshed(byTitle.Editor, byTitle.Caption!);
                }

                // AppRefiner tracks an editor once it has had focus; one App Designer just created may not be tracked yet.
                var untracked = UntrackedEditorFor(appDesigner, program, doc?.Title);
                if (untracked != null) return untracked;
                await Task.Delay(250);
            }
            Debug.Log($"CodeAssist: no editor for {program.OpenTarget}; captions now: " +
                      string.Join(" | ", appDesigner.Editors.Values.Select(e => $"\"{LiveCaption(e)}\" (cached \"{e.Caption}\")")));
            return null;
        }

        /// <summary>Asks App Designer to open the program at its event; null, or why it couldn't.</summary>
        private static async Task<string?> OpenAsync(AppDesignerProcess appDesigner, IEditorTarget program)
        {
            // Opening blocks while App Designer shows an error (readiness should have ruled that out).
            var open = Task.Run(() => appDesigner.SetOpenTarget(program.OpenTarget));
            if (await Task.WhenAny(open, Task.Delay(OpenTimeout)) != open)
                return "App Designer didn't finish opening it. Check App Designer for an error message.";
            if (!open.Result)
                return "Couldn't ask App Designer to open it (no Results window hook). Is AppRefiner attached to this App Designer?";
            return null;
        }

        /// <summary>A Scintilla window in App Designer that AppRefiner isn't tracking yet and that shows the program; registered on the way.</summary>
        private static ScintillaEditor? UntrackedEditorFor(AppDesignerProcess appDesigner, IEditorTarget program, string? docTitle)
        {
            var found = new List<IntPtr>();
            WinApi.EnumChildWindows(appDesigner.MainWindowHandle, (hwnd, _) =>
            {
                var className = new StringBuilder(256);
                WinApi.GetClassName(hwnd, className, className.Capacity);
                if (className.ToString().StartsWith("Scintilla", StringComparison.Ordinal) && !appDesigner.Editors.ContainsKey(hwnd))
                    found.Add(hwnd);
                return true;
            }, IntPtr.Zero);

            foreach (var hwnd in found)
            {
                string caption = WindowHelper.GetGrandparentWindowCaption(hwnd);
                if (caption.Length == 0 || caption == "Suppress") continue;
                bool matches = program.MatchesCaption(caption) ||
                               (docTitle != null && SameCaption(caption, docTitle));
                if (!matches) continue;
                Debug.Log($"CodeAssist: editor 0x{hwnd.ToInt64():X} \"{caption}\" wasn't tracked yet; registering it");
                return appDesigner.GetOrInitEditor(hwnd);
            }
            return null;
        }

        /// <summary>Brings the cached caption up to date (raising CaptionChanged as a focus would), so later steps key on the right program.</summary>
        private static ScintillaEditor Refreshed(ScintillaEditor editor, string liveCaption)
        {
            if (editor.Caption != liveCaption)
            {
                Debug.Log($"CodeAssist: editor 0x{editor.hWnd.ToInt64():X} caption \"{editor.Caption}\" is now \"{liveCaption}\"");
                editor.Caption = liveCaption;
            }
            return editor;
        }

        /// <summary>The editor window's caption right now, or null while App Designer shows none.</summary>
        private static string? LiveCaption(ScintillaEditor editor)
        {
            string caption = WindowHelper.GetGrandparentWindowCaption(editor.hWnd);
            return caption.Length == 0 || caption == "Suppress" ? null : caption;
        }

        private static bool SameCaption(string a, string b) => ScintillaEditor.CodeAssistKey(a) == ScintillaEditor.CodeAssistKey(b);

        /// <summary>Why the editor no longer shows the program (App Designer switched its window to another event), or null.</summary>
        private static string? SwitchedAway(ScintillaEditor editor, IEditorTarget program)
        {
            string? caption = LiveCaption(editor);
            if (caption == null || program.MatchesCaption(caption)) return null;
            Debug.Log($"CodeAssist: apply {program.OpenTarget}: editor switched to \"{caption}\"");
            return $"App Designer switched the editor to {ScintillaEditor.CodeAssistKey(caption)} before {program.Display} was written.";
        }

        /// <summary>Line endings and trailing whitespace don't count.</summary>
        private static bool Same(string a, string b) => Canonical(a) == Canonical(b);

        /// <summary><see cref="Same(string, string)"/>, or for SQL with Format SQL on, the same once both are formatted.</summary>
        private static bool Same(string a, string b, bool sql) =>
            Same(a, b) || (sql && Same(SqlDisplay.Format(a), SqlDisplay.Format(b)));

        private static string Canonical(string text)
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd());
            return string.Join("\n", lines).TrimEnd();
        }

    }
}
