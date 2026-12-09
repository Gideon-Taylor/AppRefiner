using AppRefiner.Dialogs;
using AppRefiner.LiveProject;
using System.Diagnostics;
using System.Text;

namespace AppRefiner.Commands.BuiltIn
{
    /// <summary>
    /// Phase 0 live verification of the hook's project write path (InsertItem / OpenProject).
    /// Each command snapshots before and after, because App Designer's raw return value isn't
    /// understood yet: the snapshot is what says whether the operation worked.
    /// </summary>
    internal static class DebugProjectUi
    {
        /// <summary>
        /// Runs <paramref name="work"/> off the UI thread and shows its report. The work may
        /// prompt the user first (via <see cref="Prompt"/>) and returns null to show nothing.
        /// </summary>
        public static void Run(AppDesignerProcess appDesigner, string title, Func<Task<string?>> work)
        {
            Task.Delay(100).ContinueWith(async _ =>
            {
                string? report;
                try
                {
                    report = await work();
                }
                catch (Exception ex)
                {
                    Debug.Log($"{title}: {ex}");
                    report = $"Failed: {ex.Message}";
                }
                if (report != null) ShowText(appDesigner, title, report);
            }).Unwrap();
        }

        public static string? Prompt(AppDesignerProcess appDesigner, string title, string prompt, string initialValue = "")
        {
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
            var handleWrapper = new WindowWrapper(mainHandle);
            using var dialog = new TextPromptDialog(title, prompt, initialValue, mainHandle);
            return dialog.ShowDialog(handleWrapper) == DialogResult.OK && dialog.Value.Length > 0 ? dialog.Value : null;
        }

        public static void ShowText(AppDesignerProcess appDesigner, string title, string text)
        {
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
            var handleWrapper = new WindowWrapper(mainHandle);
            new TextViewDialog(text, title, mainHandle).ShowDialog(handleWrapper);
        }

        /// <summary>
        /// An Open File dialog owned by App Designer; the chosen path, or null if cancelled. File dialogs
        /// need an STA thread, which the thread-pool threads commands run on aren't, so it gets its own.
        /// </summary>
        public static string? PickFile(AppDesignerProcess appDesigner, string title, string filter, string? initialDirectory)
        {
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
            string? chosen = null;
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var dialog = new OpenFileDialog
                    {
                        Title = title,
                        Filter = filter,
                        CheckFileExists = true,
                        InitialDirectory = initialDirectory != null && Directory.Exists(initialDirectory) ? initialDirectory : "",
                    };
                    if (dialog.ShowDialog(new WindowWrapper(mainHandle)) == DialogResult.OK) chosen = dialog.FileName;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null) throw failure;
            return chosen;
        }

        /// <summary>Shows <paramref name="text"/> with an accept button; true if accepted.</summary>
        public static bool Confirm(AppDesignerProcess appDesigner, string title, string text, string acceptText)
        {
            var mainHandle = System.Diagnostics.Process.GetProcessById((int)appDesigner.ProcessId).MainWindowHandle;
            var handleWrapper = new WindowWrapper(mainHandle);
            using var dialog = new TextViewDialog(text, title, mainHandle, acceptText);
            return dialog.ShowDialog(handleWrapper) == DialogResult.OK;
        }

        /// <summary>Takes a snapshot and appends a one-line summary; null if it couldn't be read.</summary>
        public static LiveProjectState? Snapshot(AppDesignerProcess appDesigner, StringBuilder report, string label)
        {
            var state = appDesigner.GetLiveProjectState(out string? failure);
            if (state == null)
            {
                report.AppendLine($"{label}: snapshot failed - {failure}");
                return null;
            }
            if (state.Status != LiveProjectStatus.Ok)
            {
                report.AppendLine($"{label}: snapshot {state.Status} - {state.Error}");
                return null;
            }
            int pending = state.Items.Count(i => i.IsPending);
            report.AppendLine($"{label}: project {ProjectName(state)}, {state.Items.Count} items ({pending} pending)");
            return state;
        }

        public static string ProjectName(LiveProjectState state) =>
            state.Name.Length == 0 ? "(new, never saved)" : $"\"{state.Name}\"";

        public static string DescribeItem(LiveProjectState? state, IReadOnlyList<LiveProjectKey> keys)
        {
            if (state == null) return "unknown";
            var item = state.Items.FirstOrDefault(i => i.HasKeys(keys));
            return item == null
                ? "not in project"
                : $"{LiveProjectItemStatus.Describe(item.Status)}, {item.Attrs.Describe()}, type {item.ObjectType} {item.ObjectTypeName}";
        }

        /// <summary>Informational: other items App Designer re-added along with the target.</summary>
        public static void AppendCollateral(StringBuilder report, ProjectOperationResult result)
        {
            string label = result.Status == LiveProjectStatus.NotApplied ? "added instead" : "also re-added";
            foreach (var item in result.Collateral)
            {
                report.AppendLine($"  {label}: {item.ObjectTypeName} ({item.ObjectType}) {LiveProjectKeyText.Format(item.Keys)}" +
                                  $"   [{LiveProjectItemStatus.Describe(item.Status)}, {item.Attrs.Describe()}]");
            }
        }

        public static string DescribeResult(ProjectOperationResult result, TimeSpan elapsed) =>
            $"Result: {result.Status}, appResult={result.AppResult} (0x{result.AppResult:X}), {elapsed.TotalMilliseconds:F0} ms" +
            (result.Error.Length > 0 ? $"\n        {result.Error}" : "");
    }

    // DEBUG-ONLY: was #if DEBUG (from here to end of file); un-gated for release testing. See docs/debug-only-code.md.
    /// <summary>
    /// Debug-only: insert a definition into the open project by its keys.
    /// </summary>
    public class DebugInsertProjectItemCommand : BaseCommand
    {
        public override string CommandName => "Debug: Project - Insert Item...";

        public override string CommandDescription => "Insert a definition into App Designer's open project by its keys (tests InsertItem)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Insert Project Item";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                string? input = DebugProjectUi.Prompt(appDesigner, title,
                    "Keys as CLASS=value; CLASS=value (copy a line from \"List Project Items\"). " +
                    "Add \"type=N\" to restore it as that object type, or \"flag=1\" for related definitions.");
                if (input == null) return null;

                int flag = 0;
                int? objectType = null;
                var keyParts = new List<string>();
                foreach (var part in input.Split(';'))
                {
                    var trimmed = part.Trim();
                    if (trimmed.StartsWith("flag=", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(trimmed[5..], out int f))
                        flag = f;
                    else if (trimmed.StartsWith("type=", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(trimmed[5..], out int t))
                        objectType = t;
                    else
                        keyParts.Add(trimmed);
                }
                if (!LiveProjectKeyText.TryParse(string.Join(";", keyParts), out var keys, out string? parseError))
                    return $"Couldn't parse the keys: {parseError}";

                var report = new StringBuilder();
                // With a type, go through RestoreItem (adds implicit keys and verifies);
                // without one, pass the keys to App Designer exactly as typed.
                report.AppendLine(objectType is int type
                    ? $"Restore: {LiveProjectKeyText.Format(keys)}   type={type}"
                    : $"Insert: {LiveProjectKeyText.Format(keys)}   flag={flag}");
                report.AppendLine();
                var before = DebugProjectUi.Snapshot(appDesigner, report, "Before");
                report.AppendLine($"        item: {DebugProjectUi.DescribeItem(before, keys)}");

                var sw = Stopwatch.StartNew();
                var result = objectType is int restoreType
                    ? await appDesigner.RestoreProjectItemAsync(restoreType, keys)
                    : await appDesigner.InsertProjectItemAsync(keys, flag);
                sw.Stop();
                report.AppendLine(DebugProjectUi.DescribeResult(result, sw.Elapsed));
                DebugProjectUi.AppendCollateral(report, result);

                var after = DebugProjectUi.Snapshot(appDesigner, report, "After ");
                report.AppendLine($"        item: {DebugProjectUi.DescribeItem(after, keys)}");
                if (after != null && before != null && after.Items.Count > before.Items.Count + 1)
                {
                    report.AppendLine();
                    report.AppendLine("Also added:");
                    foreach (var extra in after.Items.Where(a => !before.Items.Any(b => b.HasKeys(a.Keys)) && !a.HasKeys(keys)))
                        report.AppendLine($"  {extra.ObjectTypeName} ({extra.ObjectType}): {LiveProjectKeyText.Format(extra.Keys)}");
                }
                report.AppendLine();
                report.AppendLine("Check in App Designer: does the project tree show the item, and is the project marked modified?");
                return report.ToString();
            });
        }
    }

    /// <summary>
    /// Debug-only: open a saved project by name.
    /// </summary>
    public class DebugOpenProjectCommand : BaseCommand
    {
        public override string CommandName => "Debug: Project - Open Project...";

        public override string CommandDescription => "Open a saved project in App Designer by name (tests OpenProject)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Open Project";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                string? name = DebugProjectUi.Prompt(appDesigner, title, "Project name:");
                if (name == null) return null;

                var report = new StringBuilder();
                report.AppendLine($"Open: \"{name}\"");
                report.AppendLine();
                DebugProjectUi.Snapshot(appDesigner, report, "Before");

                var sw = Stopwatch.StartNew();
                var result = await appDesigner.OpenProjectAsync(name);
                sw.Stop();
                report.AppendLine(DebugProjectUi.DescribeResult(result, sw.Elapsed));

                var after = DebugProjectUi.Snapshot(appDesigner, report, "After ");
                if (after != null)
                {
                    bool switched = string.Equals(after.Name, name, StringComparison.OrdinalIgnoreCase);
                    report.AppendLine($"        open project {(switched ? "matches" : "does NOT match")} the requested name");
                }
                report.AppendLine();
                report.AppendLine("Check in App Designer: did the caption and project tree switch? Was there a save prompt?");
                return report.ToString();
            });
        }
    }

    /// <summary>
    /// Debug-only: re-insert every removed-but-unsaved item (App Designer's own un-remove).
    /// </summary>
    public class DebugRestoreRemovedProjectItemsCommand : BaseCommand
    {
        public override string CommandName => "Debug: Project - Restore Removed Items";

        public override string CommandDescription => "Restore every item removed from the open project but not saved (tests RestoreItem)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            DebugProjectUi.Run(appDesigner, "Restore Removed Items", async () =>
            {
                var report = new StringBuilder();
                var before = DebugProjectUi.Snapshot(appDesigner, report, "Before");
                if (before == null) return report.ToString();

                var removed = before.Items.Where(i => i.Status == LiveProjectItemStatus.RemovedUnsaved).ToList();
                if (removed.Count == 0)
                {
                    report.AppendLine();
                    report.AppendLine("No removed-but-unsaved items. Remove a saved item in App Designer first.");
                    return report.ToString();
                }

                report.AppendLine();
                foreach (var item in removed)
                {
                    var sw = Stopwatch.StartNew();
                    var result = await appDesigner.RestoreProjectItemAsync(item.ObjectType, item.Keys.ToList(), item.Attrs);
                    sw.Stop();
                    report.AppendLine($"{item.ObjectTypeName} ({item.ObjectType}): {LiveProjectKeyText.Format(item.Keys)}");
                    report.AppendLine($"  recorded: {item.Attrs.DescribeAll()}");
                    report.AppendLine("  " + DebugProjectUi.DescribeResult(result, sw.Elapsed));
                    DebugProjectUi.AppendCollateral(report, result);
                    if (result.Status is LiveProjectStatus.Unsupported or LiveProjectStatus.Fault)
                    {
                        report.AppendLine("  Stopping: the write path isn't working on this build.");
                        break;
                    }
                }

                report.AppendLine();
                var after = DebugProjectUi.Snapshot(appDesigner, report, "After ");
                foreach (var item in removed)
                {
                    report.AppendLine($"  {LiveProjectKeyText.Format(item.Keys)}: {DebugProjectUi.DescribeItem(after, item.Keys)}");
                    var restored = after?.Items.FirstOrDefault(i => i.HasKeys(item.Keys));
                    if (restored != null && restored.Attrs != item.Attrs)
                        report.AppendLine($"    upgrade values differ: now {restored.Attrs.DescribeAll()}");
                }
                // Anything else whose status or Upgrade-tab values changed during the restore.
                if (after != null)
                {
                    var others = after.Items
                        .Where(a => !removed.Any(r => r.HasKeys(a.Keys)))
                        .Select(a => (now: a, was: before.Items.FirstOrDefault(b => b.HasKeys(a.Keys))))
                        .Where(p => p.was == null || p.was.Status != p.now.Status || p.was.Attrs != p.now.Attrs)
                        .ToList();
                    var gone = before.Items.Where(b => !after.Items.Any(a => a.HasKeys(b.Keys))).ToList();
                    if (others.Count > 0 || gone.Count > 0)
                    {
                        report.AppendLine();
                        report.AppendLine("Other items that changed during the restore:");
                        foreach (var (now, was) in others)
                        {
                            string from = was == null
                                ? "new"
                                : $"{LiveProjectItemStatus.Describe(was.Status)}, {was.Attrs.DescribeAll()}";
                            report.AppendLine($"  {now.ObjectTypeName} ({now.ObjectType}): {LiveProjectKeyText.Format(now.Keys)}");
                            report.AppendLine($"    was: {from}");
                            report.AppendLine($"    now: {LiveProjectItemStatus.Describe(now.Status)}, {now.Attrs.DescribeAll()}");
                        }
                        foreach (var g in gone)
                            report.AppendLine($"  gone: {g.ObjectTypeName} ({g.ObjectType}): {LiveProjectKeyText.Format(g.Keys)}");
                    }
                }

                report.AppendLine();
                report.AppendLine("Expected: each item is back in the project tree, with its original Upgrade-tab values.");
                return report.ToString();
            });
        }
    }

    /// <summary>
    /// Debug-only probe for code assist: open a definition (PeopleCode at a given event) through the
    /// Results-list navigation Go To Definition uses, then report which window App Designer opened
    /// or switched, the keys it reports, and the Scintilla editor AppRefiner picked up for it.
    /// Questions: does it open an event that has no program yet, and can we find the editor after?
    /// </summary>
    public class DebugOpenDefinitionCommand : BaseCommand
    {
        private const int ClassMethod = 12;

        public override string CommandName => "Debug: Project - Open Definition At Event...";

        public override string CommandDescription => "Open a definition by open-target string (RECORD.X.FIELD.Y.METHOD.Z) and report the window and editor (tests opening for code assist)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Open Definition At Event";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                // Default: the first PeopleCode item in the project (any item with a METHOD key).
                string initial = "RECORD.MYREC.FIELD.MYFIELD.METHOD.FieldChange";
                var project = appDesigner.GetLiveProjectState(out _);
                var pcItem = project?.Items.FirstOrDefault(i => i.Keys.Any(k => k.ClassId == ClassMethod));
                if (pcItem != null) initial = ToTarget(pcItem.Keys);

                string? target = DebugProjectUi.Prompt(appDesigner, title,
                    "Open-target string: CLASS.value pairs joined with dots, e.g. RECORD.X.FIELD.Y.METHOD.FieldFormula. " +
                    "Try an existing event, another event of an open program, and an event with no code yet.", initial);
                if (target == null) return null;

                var report = new StringBuilder();
                report.AppendLine($"Target: {target}");
                report.AppendLine();

                var before = appDesigner.GetOpenDefinitions(false, out string? beforeFailure);
                var beforeEditors = SnapshotEditors(appDesigner);
                if (before == null) report.AppendLine($"Before: open definitions failed - {beforeFailure}");
                else
                {
                    report.AppendLine($"Before: {before.Definitions.Count} open definition(s), {beforeEditors.Count} tracked editor(s)");
                    foreach (var d in before.Definitions) report.AppendLine($"  {Describe(d)}");
                }
                report.AppendLine();

                var sw = Stopwatch.StartNew();
                bool sent = appDesigner.SetOpenTarget(target);
                report.AppendLine($"SetOpenTarget: {(sent ? "sent" : "FAILED (no hook, no Results list, or target too long)")}, {sw.ElapsedMilliseconds} ms");

                // Poll: App Designer opens synchronously, but AppRefiner registers editors from
                // window events, which arrive a little later.
                OpenDefinitions? after = null;
                List<(IntPtr Hwnd, string Caption)> newEditors = new();
                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(250);
                    after = appDesigner.GetOpenDefinitions(false, out _);
                    newEditors = SnapshotEditors(appDesigner).Where(e => !beforeEditors.Any(b => b.Hwnd == e.Hwnd)).ToList();
                    bool changed = after != null && before != null &&
                        (after.Definitions.Count != before.Definitions.Count ||
                         after.Definitions.Any(a => !before.Definitions.Any(b => SameDoc(a, b))));
                    if (changed && newEditors.Count > 0) break;
                    if (changed && i >= 8) break;   // switched an existing window: no new editor expected
                }
                report.AppendLine($"Waited {sw.ElapsedMilliseconds} ms");
                report.AppendLine();

                if (after == null) report.AppendLine("After: open definitions failed");
                else
                {
                    report.AppendLine($"After: {after.Definitions.Count} open definition(s)");
                    foreach (var d in after.Definitions)
                    {
                        string mark = before == null ? "" :
                            before.Definitions.Any(b => SameDoc(d, b)) ? "   " :
                            before.Definitions.Any(b => b.Title == d.Title) ? " * " : " + ";
                        report.AppendLine($"{mark}{Describe(d)}");
                    }
                    report.AppendLine("  (+ new window, * same window now reporting different keys)");
                }
                report.AppendLine();
                report.AppendLine(newEditors.Count == 0 ? "New Scintilla editors: none" : "New Scintilla editors:");
                foreach (var (hwnd, caption) in newEditors)
                {
                    report.AppendLine($"  0x{hwnd.ToInt64():X} \"{caption}\"");
                    if (appDesigner.Editors.TryGetValue(hwnd, out var editor))
                    {
                        string text = ScintillaManager.GetScintillaText(editor) ?? "";
                        report.AppendLine($"    {text.Length} chars: {Preview(text)}");
                    }
                }

                report.AppendLine();
                report.AppendLine("Check in App Designer: which window and event are showing? For an event with no code, " +
                                  "is it an empty editor on that event, an error, or something else?");
                return report.ToString();
            });
        }

        private static string ToTarget(IReadOnlyList<LiveProjectKey> keys) =>
            string.Join(".", keys.Select(k => $"{LiveProjectKeyText.ClassName(k.ClassId)}.{k.Value}"));

        private static List<(IntPtr Hwnd, string Caption)> SnapshotEditors(AppDesignerProcess appDesigner)
        {
            try
            {
                return appDesigner.Editors.Values.Select(e => (e.hWnd, e.Caption ?? "")).ToList();
            }
            catch (InvalidOperationException)
            {
                return new();   // changed while copying (UI thread registering an editor); next poll retries
            }
        }

        private static bool SameDoc(OpenDefinition a, OpenDefinition b) =>
            a.Title == b.Title && a.Keys.SequenceEqual(b.Keys);

        private static string Describe(OpenDefinition d) =>
            $"{d.DocClassName,-22} \"{d.Title}\"  [{LiveProjectKeyText.Format(d.Keys)}]{(d.Modified ? " (modified)" : "")}";

        private static string Preview(string text)
        {
            string flat = text.Replace("\r", "").Replace("\n", " | ");
            return flat.Length <= 80 ? flat : flat[..80] + "...";
        }
    }

    /// <summary>
    /// Debug-only probe for code assist's apply step: open a PeopleCode event (Results-list route),
    /// find its editor the way apply will (open definition with those keys, then the tracked editor
    /// with that caption; a record field's PeopleCode window is reused across events), and put a
    /// probe comment at the top of its text. Then check by hand that App Designer treats it as an
    /// edit and keeps it when the window is switched to another event and back.
    /// </summary>
    public class DebugWriteCodeAtEventCommand : BaseCommand
    {
        public override string CommandName => "Debug: Project - Write Code At Event...";

        public override string CommandDescription => "Open a PeopleCode event and write a probe comment into its editor (tests code assist apply)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Write Code At Event";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                string? target = DebugProjectUi.Prompt(appDesigner, title,
                    "Open-target string of the event to write into (RECORD.X.FIELD.Y.METHOD.Z). " +
                    "A probe comment goes at the top; nothing is saved.",
                    "RECORD.WEBLIB_IS_CV_UC.FIELD.ISCRIPT1.METHOD.FieldChange");
                if (target == null) return null;
                var keys = ParseTarget(target);
                if (keys == null) return "Couldn't read the target: expected CLASS.value pairs, e.g. RECORD.X.FIELD.Y.METHOD.Z.";

                var report = new StringBuilder();
                report.AppendLine($"Target: {target}");
                report.AppendLine($"Keys:   {LiveProjectKeyText.Format(keys)}");
                report.AppendLine();

                appDesigner.SetOpenTarget(target);

                // Find the document with these keys, then the editor showing its caption.
                OpenDefinition? doc = null;
                ScintillaEditor? editor = null;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 5000 && editor == null)
                {
                    await Task.Delay(200);
                    var open = appDesigner.GetOpenDefinitions(false, out _);
                    doc = open?.Definitions.FirstOrDefault(d => d.Keys.SequenceEqual(keys));
                    if (doc == null) continue;
                    try
                    {
                        editor = appDesigner.Editors.Values.FirstOrDefault(e => e.Caption == doc.Title);
                    }
                    catch (InvalidOperationException) { }
                }
                report.AppendLine(doc == null
                    ? $"Document: NOT FOUND after {sw.ElapsedMilliseconds} ms"
                    : $"Document: {doc.DocClassName} \"{doc.Title}\"{(doc.Modified ? " (modified)" : "")}, found after {sw.ElapsedMilliseconds} ms");
                if (editor == null)
                {
                    report.AppendLine("Editor: NOT FOUND (no tracked Scintilla editor with that caption)");
                    return report.ToString();
                }
                report.AppendLine($"Editor: 0x{editor.hWnd.ToInt64():X} \"{editor.Caption}\"");

                string before = ScintillaManager.GetScintillaText(editor) ?? "";
                string probe = $"/* AppRefiner code assist probe {DateTime.Now:HH:mm:ss} */";
                string updated = before.Length == 0 ? probe : probe + "\r\n" + before;
                bool written = ScintillaManager.SetScintillaText(editor, updated);
                await Task.Delay(300);
                string after = ScintillaManager.GetScintillaText(editor) ?? "";
                report.AppendLine($"Write: {(written ? "sent" : "FAILED")}; text {before.Length} -> {after.Length} chars; " +
                                  $"starts with probe: {after.StartsWith(probe, StringComparison.Ordinal)}");

                var reopened = appDesigner.GetOpenDefinitions(false, out _)?.Definitions.FirstOrDefault(d => d.Keys.SequenceEqual(keys));
                report.AppendLine($"Document modified afterwards: {(reopened == null ? "unknown (not found)" : reopened.Modified ? "yes" : "NO")}");

                report.AppendLine();
                report.AppendLine("Now check in App Designer, without saving:");
                report.AppendLine("  1. Is the window title marked modified (*), and the probe comment visible?");
                report.AppendLine("  2. Switch the event drop-down to another event and back: is the comment still there?");
                report.AppendLine("  3. Close the window: does App Designer ask to save? (Answer No.)");
                return report.ToString();
            });
        }

        /// <summary>"RECORD.X.FIELD.Y.METHOD.Z" -> keys; null if it isn't CLASS.value pairs.</summary>
        private static List<LiveProjectKey>? ParseTarget(string target)
        {
            var parts = target.Split('.');
            if (parts.Length == 0 || parts.Length % 2 != 0) return null;
            var keys = new List<LiveProjectKey>();
            for (int i = 0; i < parts.Length; i += 2)
            {
                if (!Enum.TryParse(parts[i], true, out AppRefiner.Database.PSCLASSID cls) || cls == AppRefiner.Database.PSCLASSID.NONE) return null;
                keys.Add(new LiveProjectKey((int)cls, parts[i + 1]));
            }
            return keys;
        }
    }

    /// <summary>
    /// Debug-only: remove an item from the open project (unsaved) through the hook's RemoveItem,
    /// as project recovery does for removals that weren't saved.
    /// </summary>
    public class DebugRemoveProjectItemCommand : BaseCommand
    {
        public override string CommandName => "Debug: Project - Remove Item...";

        public override string CommandDescription => "Remove an item from App Designer's open project by its keys (tests RemoveItem)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Remove Project Item";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                var report = new StringBuilder();
                var before = DebugProjectUi.Snapshot(appDesigner, report, "Before");
                if (before == null) return report.ToString();

                // Default to the first saved item, so the common test is one click.
                var saved = before.Items.FirstOrDefault(i => i.Status == LiveProjectItemStatus.Saved);
                string initial = saved == null ? "" : $"{LiveProjectKeyText.Format(saved.Keys)}; type={saved.ObjectType}";
                string? input = DebugProjectUi.Prompt(appDesigner, title,
                    "Keys as CLASS=value; ... (copy a line from \"List Project Items\") plus \"type=N\".", initial);
                if (input == null) return null;

                int? objectType = null;
                var keyParts = new List<string>();
                foreach (var part in input.Split(';'))
                {
                    var trimmed = part.Trim();
                    if (trimmed.StartsWith("type=", StringComparison.OrdinalIgnoreCase) && int.TryParse(trimmed[5..], out int t))
                        objectType = t;
                    else
                        keyParts.Add(trimmed);
                }
                if (objectType is not int type) return "Add \"type=N\" (the item's object type).";
                if (!LiveProjectKeyText.TryParse(string.Join(";", keyParts), out var keys, out string? parseError))
                    return $"Couldn't parse the keys: {parseError}";

                report.AppendLine();
                report.AppendLine($"Remove: {LiveProjectKeyText.Format(keys)}   type={type}");
                report.AppendLine($"  item before: {DebugProjectUi.DescribeItem(before, keys)}");

                var sw = Stopwatch.StartNew();
                var result = await appDesigner.RemoveProjectItemAsync(type, keys);
                sw.Stop();
                report.AppendLine(DebugProjectUi.DescribeResult(result, sw.Elapsed));

                var after = DebugProjectUi.Snapshot(appDesigner, report, "After ");
                report.AppendLine($"  item after: {DebugProjectUi.DescribeItem(after, keys)}");
                if (after != null)
                {
                    var changed = after.Items
                        .Where(a => !a.HasKeys(keys))
                        .Where(a => before.Items.FirstOrDefault(b => b.HasKeys(a.Keys)) is not { } b || b.Status != a.Status)
                        .ToList();
                    foreach (var c in changed)
                        report.AppendLine($"  also changed: {c.ObjectTypeName} {LiveProjectKeyText.Format(c.Keys)} -> {LiveProjectItemStatus.Describe(c.Status)}");
                }

                report.AppendLine();
                report.AppendLine("Check in App Designer: is the item gone from the tree, and the project marked modified?");
                report.AppendLine("Then: \"Restore Removed Items\" should bring it back; saving instead should drop its PSPROJECTITEM row.");
                return report.ToString();
            });
        }
    }

    /// <summary>
    /// Debug-only: for project recovery, can a Delete-action item be put back after its definition
    /// is gone? App Designer adds a deleted definition to the project as a Delete item; if it
    /// crashes before the project is saved, the definition no longer exists to delete again.
    /// This restores keys that need not exist, with Delete upgrade values copied from a
    /// Delete item already in the project (same object type preferred) or made up when there is none.
    /// </summary>
    public class DebugRestoreAsDeleteCommand : BaseCommand
    {
        private const string MissingName = "ZZ_AR_NO_SUCH_FLD";
        private const int DeleteAction = 1;

        public override string CommandName => "Debug: Project - Restore Missing Item As Delete...";

        public override string CommandDescription => "Restore a definition that doesn't exist into the open project as a Delete item (tests recovery of deletes)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            const string title = "Restore Missing Item As Delete";
            DebugProjectUi.Run(appDesigner, title, async () =>
            {
                var report = new StringBuilder();
                var before = DebugProjectUi.Snapshot(appDesigner, report, "Before");
                if (before == null) return report.ToString();

                // Default to a field's key layout as the project reports it, with a made-up name.
                var fieldItem = before.Items.FirstOrDefault(i => i.ObjectType == 2 && i.Keys.Count > 0);
                string initial = fieldItem == null
                    ? $"FIELD={MissingName}; type=2"
                    : LiveProjectKeyText.Format(fieldItem.Keys.Take(fieldItem.Keys.Count - 1)
                          .Append(new LiveProjectKey(fieldItem.Keys[^1].ClassId, MissingName))) + "; type=2";

                string? input = DebugProjectUi.Prompt(appDesigner, title,
                    "Keys of a definition that does NOT exist, as CLASS=value; ... plus \"type=N\" (2 = field).", initial);
                if (input == null) return null;

                int? objectType = null;
                var keyParts = new List<string>();
                foreach (var part in input.Split(';'))
                {
                    var trimmed = part.Trim();
                    if (trimmed.StartsWith("type=", StringComparison.OrdinalIgnoreCase) && int.TryParse(trimmed[5..], out int t))
                        objectType = t;
                    else
                        keyParts.Add(trimmed);
                }
                if (objectType is not int type) return "Add \"type=N\" (the item's object type, 2 for a field).";
                if (!LiveProjectKeyText.TryParse(string.Join(";", keyParts), out var keys, out string? parseError))
                    return $"Couldn't parse the keys: {parseError}";

                var template = before.Items.FirstOrDefault(i => i.ObjectType == type && i.Attrs.Valid && i.Attrs.UpgradeAction == DeleteAction)
                               ?? before.Items.FirstOrDefault(i => i.Attrs.Valid && i.Attrs.UpgradeAction == DeleteAction);
                var attrs = template?.Attrs ?? new LiveProjectItemAttrs(
                    Valid: true, SourceStatus: 0, TargetStatus: 0, UpgradeAction: DeleteAction, TakeAction: 1,
                    CopyDone: 0, Attr5: 0, Flag0: 0, Flag1: 0, Flag2: 0, Flag3: 0);

                report.AppendLine();
                report.AppendLine($"Restore: {LiveProjectKeyText.Format(keys)}   type={type}");
                report.AppendLine(template == null
                    ? "  upgrade values: made up (no Delete item in the project to copy) - "
                    : $"  upgrade values: copied from {template.ObjectTypeName} {LiveProjectKeyText.Format(template.Keys)} - ");
                report.AppendLine($"    {attrs.DescribeAll()}");
                report.AppendLine($"  item before: {DebugProjectUi.DescribeItem(before, keys)}");

                var sw = Stopwatch.StartNew();
                var result = await appDesigner.RestoreProjectItemAsync(type, keys, attrs);
                sw.Stop();
                report.AppendLine(DebugProjectUi.DescribeResult(result, sw.Elapsed));
                DebugProjectUi.AppendCollateral(report, result);

                var after = DebugProjectUi.Snapshot(appDesigner, report, "After ");
                report.AppendLine($"  item after: {DebugProjectUi.DescribeItem(after, keys)}");
                var restored = after?.Items.FirstOrDefault(i => i.HasKeys(keys));
                if (restored != null)
                    report.AppendLine($"    {restored.Attrs.DescribeAll()}");

                report.AppendLine();
                report.AppendLine("Check in App Designer: is the item in the project tree with Action = Delete?");
                report.AppendLine("If so, save the project and check its PSPROJECTITEM row (UPGRADEACTION 1).");
                return report.ToString();
            });
        }
    }

    /// <summary>
    /// Debug-only: toggles the hook's project change notifications and logs each one, with a
    /// fresh snapshot summary, to the Debug Console. Tests the change hook (one notification per
    /// insert, remove, Upgrade edit, save and open; coalescing; clean uninstall).
    /// </summary>
    public class DebugWatchProjectChangesCommand : BaseCommand
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<AppDesignerProcess, WatchState> Watches = new();

        private sealed class WatchState
        {
            public int Notifications;
            public int LastItemCount = -1;
            public int LastPending = -1;
        }

        public override string CommandName => "Debug: Project - Toggle Change Watch";

        public override string CommandDescription => "Log App Designer's project change notifications to the Debug Console (tests the change hook)";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            bool watching;
            lock (Sync) watching = Watches.ContainsKey(appDesigner);

            string message;
            if (watching)
            {
                appDesigner.ProjectChanged -= OnProjectChanged;
                appDesigner.StopProjectWatch();
                lock (Sync) Watches.Remove(appDesigner);
                message = "Stopped watching project changes.";
            }
            else if (appDesigner.StartProjectWatch(out string? failure))
            {
                lock (Sync) Watches[appDesigner] = new WatchState();
                appDesigner.ProjectChanged += OnProjectChanged;
                message = "Watching project changes. Each one is logged to the Debug Console " +
                          "(\"Debug: Open Debug Console\"). Run this command again to stop.";
            }
            else
            {
                message = $"Couldn't start watching: {failure}\nRecovery would fall back to polling on this build.";
            }

            Debug.Log($"DebugWatchProjectChanges: {message}");
            Task.Delay(100).ContinueWith(_ => DebugProjectUi.ShowText(appDesigner, "Project Change Watch", message));
        }

        private static void OnProjectChanged(AppDesignerProcess appDesigner, bool modified)
        {
            WatchState? state;
            lock (Sync) Watches.TryGetValue(appDesigner, out state);
            if (state == null) return;
            int n = Interlocked.Increment(ref state.Notifications);

            // Snapshot off the UI thread. Busy means a project operation (ours) is still running;
            // its own changes will produce another notification, but retry briefly anyway.
            Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                LiveProjectState? snap = null;
                string? failure = null;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    snap = appDesigner.GetLiveProjectState(out failure);
                    if (snap?.Status != LiveProjectStatus.Busy) break;
                    await Task.Delay(200);
                }
                sw.Stop();

                if (snap == null || snap.Status != LiveProjectStatus.Ok)
                {
                    Debug.Log($"Project change #{n} (modified={modified}): snapshot failed - {failure ?? $"{snap?.Status} {snap?.Error}"}");
                    return;
                }

                int pending = snap.Items.Count(i => i.IsPending);
                string delta = state.LastItemCount < 0
                    ? ""
                    : $" (items {snap.Items.Count - state.LastItemCount:+0;-0;0}, pending {pending - state.LastPending:+0;-0;0})";
                state.LastItemCount = snap.Items.Count;
                state.LastPending = pending;
                Debug.Log($"Project change #{n} (modified={modified}): project {DebugProjectUi.ProjectName(snap)}, " +
                          $"{snap.Items.Count} items, {pending} pending{delta}, snapshot {sw.ElapsedMilliseconds} ms");
            });
        }
    }
    /// <summary>
    /// Debug-only: toggles <see cref="AppPackagePathCompleter"/>, which adds the parent packages
    /// of any app class added to the project. Results go to the Debug Console.
    /// </summary>
    public class DebugAutoAddParentPackagesCommand : BaseCommand
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<AppDesignerProcess, AppPackagePathCompleter> Completers = new();

        public override string CommandName => "Debug: Project - Toggle Auto-add Parent Packages";

        public override string CommandDescription => "When an app class is added to the project, add its missing application packages too";

        public override bool RequiresActiveEditor => false;

        public override bool IsEnabled(CommandContext context) => context.ActiveAppDesigner != null;

        public override void Execute(CommandContext context)
        {
            var appDesigner = context.ActiveAppDesigner;
            if (appDesigner == null) return;

            AppPackagePathCompleter? existing;
            lock (Sync)
            {
                Completers.Remove(appDesigner, out existing);
            }

            string message;
            if (existing != null)
            {
                existing.Dispose();
                message = "Stopped adding parent packages.";
            }
            else
            {
                var completer = AppPackagePathCompleter.Start(appDesigner, out string? failure);
                if (completer != null)
                {
                    lock (Sync) Completers[appDesigner] = completer;
                    message = "Adding parent packages for app classes added to the project. Each package added " +
                              "is logged to the Debug Console. Run this command again to stop.";
                }
                else
                {
                    message = $"Couldn't start watching the project: {failure}";
                }
            }

            Debug.Log($"DebugAutoAddParentPackages: {message}");
            Task.Delay(100).ContinueWith(_ => DebugProjectUi.ShowText(appDesigner, "Auto-add Parent Packages", message));
        }
    }

}
