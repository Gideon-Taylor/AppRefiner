using AppRefiner.CodeAssist;
using AppRefiner.Properties;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using System.Runtime.InteropServices;
using System.Text;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Review of a code assist session's changes, non-modal and owned by App Designer: the changed files
    /// by category (code to apply into App Designer, definitions and other files to handle by hand),
    /// each code change's readiness, and a diff against the baseline.
    /// Apply puts code into an App Designer editor (unsaved) and marks it applied; Mark Done marks what
    /// was handled by hand; both stay listed, with their diffs, until Finish Review reads back from the
    /// database what was actually saved and makes that the baseline. Reject puts a file back as synced.
    /// </summary>
    public class CodeAssistReviewWindow : Form
    {
        private readonly CodeAssistSession session;
        private readonly IntPtr owner;
        private readonly Label summaryLabel = new();
        private readonly ListView list = new();
        private readonly TextBox detailsBox = new();
        private readonly CheckBox fullFileCheck = new();
        private readonly NumericUpDown contextLines = new();
        private readonly Label contextLabel = new();
        private readonly Button prevChangeButton = new();
        private readonly Button nextChangeButton = new();
        private readonly Label changePositionLabel = new();
        private IReadOnlyList<int> changeLines = Array.Empty<int>();
        private readonly RichTextBox diffBox = new();
        private readonly Label resultLabel = new();
        private readonly Button applyButton = new();
        private readonly Button rejectButton = new();
        private readonly Button doneButton = new();
        private readonly Button applyAllButton = new();
        private readonly Button refreshButton = new();
        private readonly Button finishButton = new();
        private readonly Button closeButton = new();
        private readonly ToolTip toolTip = new();
        private List<ReviewItem> items = new();
        private bool busy;
        private int diffRequest;
        private int showRequest;
        private bool populating;
        private readonly SemaphoreSlim showLock = new(1, 1);

        public CodeAssistReviewWindow(CodeAssistSession session, IntPtr owner)
        {
            this.session = session;
            this.owner = owner;
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            SuspendLayout();
            Text = $"Review Agent Changes: {session.ProjectName}";
            Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            ClientSize = new Size(1180, 720);
            MinimumSize = new Size(900, 460);
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            MinimizeBox = false;
            KeyPreview = true;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 3,
                Padding = new Padding(10),
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36F));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 74F));

            summaryLabel.Dock = DockStyle.Fill;
            summaryLabel.TextAlign = ContentAlignment.MiddleLeft;
            summaryLabel.Font = new Font("Segoe UI", 10F, FontStyle.Bold, GraphicsUnit.Point);
            summaryLabel.Text = "Checking the agent's changes...";
            layout.Controls.Add(summaryLabel, 0, 0);
            layout.SetColumnSpan(summaryLabel, 2);

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.ShowGroups = true;
            list.ShowItemToolTips = true;
            list.Columns.Add("", 22);
            list.Columns.Add("File", 270);
            list.Columns.Add("Status", 110);
            list.Groups.Add(new ListViewGroup("code", "Code: apply into App Designer"));
            list.Groups.Add(new ListViewGroup("definition", "Definitions: change in App Designer by hand"));
            list.Groups.Add(new ListViewGroup("other", "Notes and other files"));
            list.SelectedIndexChanged += (s, e) => ShowSelected();
            // Clicking the already-selected applied change brings App Designer back to it (no selection change fires).
            list.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left && !busy && Selected is { Status: ReviewStatus.Applied, Program: not null } item &&
                    list.HitTest(e.Location).Item?.Tag == item)
                    _ = ShowInAppDesignerAsync(item);
            };
            list.DoubleClick += async (s, e) => { if (Selected is { CanApply: true } item) await ApplyAsync(new[] { item }); };
            layout.Controls.Add(list, 0, 1);

            var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(8, 0, 0, 0) };
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 84F));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            detailsBox.Dock = DockStyle.Fill;
            detailsBox.Multiline = true;
            detailsBox.ReadOnly = true;
            detailsBox.ScrollBars = ScrollBars.Vertical;
            detailsBox.BackColor = SystemColors.Window;
            right.Controls.Add(detailsBox, 0, 0);

            var diffOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(0, 3, 0, 0) };
            fullFileCheck.Text = "Full file";
            fullFileCheck.AutoSize = true;
            fullFileCheck.Checked = Settings.Default.CodeAssistDiffFullFile;
            fullFileCheck.Margin = new Padding(0, 3, 16, 0);
            contextLabel.Text = "Context lines:";
            contextLabel.AutoSize = true;
            contextLabel.Margin = new Padding(0, 5, 4, 0);
            contextLines.Minimum = 0;
            contextLines.Maximum = 200;
            contextLines.Width = 60;
            contextLines.Value = Math.Clamp(Settings.Default.CodeAssistDiffContext, 0, 200);
            prevChangeButton.Text = "\u25B2 Previous";
            nextChangeButton.Text = "Next \u25BC";
            foreach (var b in new[] { prevChangeButton, nextChangeButton })
            {
                b.AutoSize = true;
                b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                b.Margin = new Padding(0, 0, 4, 0);
                b.Padding = new Padding(4, 0, 4, 0);
            }
            prevChangeButton.Margin = new Padding(16, 0, 4, 0);
            prevChangeButton.Click += (s, e) => GoToChange(-1);
            nextChangeButton.Click += (s, e) => GoToChange(+1);
            changePositionLabel.AutoSize = true;
            changePositionLabel.Margin = new Padding(4, 5, 0, 0);
            changePositionLabel.ForeColor = SystemColors.GrayText;
            diffOptions.Controls.AddRange(new Control[] { fullFileCheck, contextLabel, contextLines, prevChangeButton, nextChangeButton, changePositionLabel });
            fullFileCheck.CheckedChanged += (s, e) =>
            {
                Settings.Default.CodeAssistDiffFullFile = fullFileCheck.Checked;
                Settings.Default.Save();
                contextLines.Enabled = contextLabel.Enabled = !fullFileCheck.Checked;
                UpdateChangeNavigation();
                ShowDiff();
            };
            contextLines.ValueChanged += (s, e) =>
            {
                Settings.Default.CodeAssistDiffContext = (int)contextLines.Value;
                Settings.Default.Save();
                ShowDiff();
            };
            contextLines.Enabled = contextLabel.Enabled = !fullFileCheck.Checked;
            toolTip.SetToolTip(prevChangeButton, "Previous change (Shift+F8)");
            toolTip.SetToolTip(nextChangeButton, "Next change (F8)");
            UpdateChangeNavigation();
            right.Controls.Add(diffOptions, 0, 1);

            diffBox.Dock = DockStyle.Fill;
            diffBox.ReadOnly = true;
            diffBox.WordWrap = false;
            diffBox.VScroll += (s, e) => { if (fullFileCheck.Checked) UpdateChangeNavigation(); };
            diffBox.BackColor = Color.White;
            diffBox.Font = new Font("Consolas", 9F, FontStyle.Regular, GraphicsUnit.Point);
            right.Controls.Add(diffBox, 0, 2);
            layout.Controls.Add(right, 1, 1);

            var bottom = new Panel { Dock = DockStyle.Fill };
            resultLabel.Location = new Point(0, 4);
            resultLabel.Size = new Size(1140, 20);
            resultLabel.ForeColor = SystemColors.GrayText;
            resultLabel.AutoEllipsis = true;
            bottom.Controls.Add(resultLabel);

            int y = 32;
            Style(applyButton, "Apply", new Point(0, y), 100, Color.FromArgb(0, 120, 215));
            Style(rejectButton, "Reject", new Point(108, y), 100, Color.FromArgb(100, 100, 100));
            Style(doneButton, "Mark Done", new Point(216, y), 120, Color.FromArgb(100, 100, 100));
            applyButton.Click += async (s, e) => { if (Selected is { } item) await ApplyAsync(new[] { item }); };
            rejectButton.Click += (s, e) => Reject();
            doneButton.Click += (s, e) => ToggleDone();

            Style(closeButton, "Close", new Point(0, y), 90, Color.FromArgb(100, 100, 100));
            Style(finishButton, "Finish Review...", new Point(0, y), 140, Color.FromArgb(0, 120, 215));
            Style(refreshButton, "Check Again", new Point(0, y), 110, Color.FromArgb(100, 100, 100));
            Style(applyAllButton, "Apply All Ready", new Point(0, y), 140, Color.FromArgb(100, 100, 100));
            applyAllButton.Click += async (s, e) =>
                await ApplyAsync(items.Where(i => i.CanApply && i.Status == ReviewStatus.Pending).ToList());
            refreshButton.Click += async (s, e) => await LoadAsync();
            finishButton.Click += async (s, e) => await FinishAsync();
            closeButton.Click += (s, e) => Close();
            bottom.Controls.AddRange(new Control[] { applyButton, rejectButton, doneButton, applyAllButton, refreshButton, finishButton, closeButton });
            bottom.Resize += (s, e) => LayoutRightButtons(bottom);
            layout.Controls.Add(bottom, 0, 2);
            layout.SetColumnSpan(bottom, 2);

            toolTip.SetToolTip(applyButton, "Open the program in App Designer and put the agent's version in its editor, unsaved");
            toolTip.SetToolTip(rejectButton, "Put the file back as it was synced (the agent's version is lost)");
            toolTip.SetToolTip(doneButton, "Handled by hand, or nothing to put into App Designer");
            toolTip.SetToolTip(applyAllButton, "Apply every ready change that isn't applied yet");
            toolTip.SetToolTip(refreshButton, "Look for changes and check readiness again (after creating a record a change is waiting for, say)");
            toolTip.SetToolTip(finishButton, "After saving in App Designer: read the applied and done changes back from the database and make that the baseline");

            Controls.Add(layout);
            ResumeLayout(false);
            PerformLayout();
        }

        private void LayoutRightButtons(Panel bottom)
        {
            int x = bottom.ClientSize.Width;
            foreach (var b in new[] { closeButton, finishButton, refreshButton, applyAllButton })
            {
                x -= b.Width;
                b.Left = x;
                x -= 8;
            }
            resultLabel.Width = Math.Max(100, bottom.ClientSize.Width);
        }

        private static void Style(Button b, string text, Point location, int width, Color color)
        {
            b.Text = text;
            b.Location = location;
            b.Size = new Size(width, 30);
            b.BackColor = color;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
        }

        private ReviewItem? Selected => list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag as ReviewItem : null;

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero) WindowHelper.CenterFormOnWindow(this, owner);
            await LoadAsync();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape && !busy) Close();
            else if (e.KeyCode == Keys.F8 && fullFileCheck.Checked)
            {
                GoToChange(e.Shift ? -1 : +1);
                e.Handled = true;
            }
        }

        /// <summary>Reads the changes and checks readiness (database), keeping the selection where it can.</summary>
        public async Task LoadAsync()
        {
            if (busy) return;
            SetBusy(true, "Checking the agent's changes...");
            string? selectedPath = Selected?.Path;
            try
            {
                items = await Task.Run(() => ReviewPlanner.Plan(session, session.Repository.Changes()));
                resultLabel.Text = "";
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: review failed: {ex}");
                resultLabel.Text = $"Couldn't read the changes: {ex.Message}";
            }
            finally
            {
                SetBusy(false, null);
            }
            if (IsDisposed) return;
            Populate(selectedPath);
        }

        private void Populate(string? selectPath)
        {
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var item in items)
            {
                string mark = item.File.Change switch { FileChange.Added => "+", FileChange.Deleted => "-", _ => "~" };
                var row = new ListViewItem(new[] { mark, item.Path, item.StatusText })
                {
                    Tag = item,
                    Group = list.Groups[item.Category switch
                    {
                        ReviewCategory.Code => 0,
                        ReviewCategory.Definition => 1,
                        _ => 2,
                    }],
                    UseItemStyleForSubItems = false,
                    ToolTipText = item.Details(),
                };
                row.SubItems[2].ForeColor = item.Status switch
                {
                    ReviewStatus.Applied => Color.FromArgb(0, 90, 200),
                    ReviewStatus.Done => SystemColors.GrayText,
                    _ => item.Readiness switch
                    {
                        Readiness.Ready => Color.FromArgb(0, 128, 0),
                        Readiness.ReadyWithWarnings => Color.FromArgb(190, 120, 0),
                        Readiness.Waiting => Color.FromArgb(190, 0, 0),
                        _ => SystemColors.GrayText,
                    },
                };
                list.Items.Add(row);
            }
            list.EndUpdate();

            int pending = items.Count(i => i.Status == ReviewStatus.Pending);
            int ready = items.Count(i => i.Status == ReviewStatus.Pending && i.CanApply);
            int waiting = items.Count(i => i.Status == ReviewStatus.Pending && i.Readiness == Readiness.Waiting);
            int applied = items.Count(i => i.Status == ReviewStatus.Applied);
            int done = items.Count(i => i.Status == ReviewStatus.Done);
            summaryLabel.Text = items.Count == 0
                ? "Nothing left to review."
                : $"{items.Count} change{(items.Count == 1 ? "" : "s")}: {pending} pending ({ready} ready to apply" +
                  $"{(waiting > 0 ? $", {waiting} waiting" : "")}), {applied} applied, {done} done";

            var select = list.Items.Cast<ListViewItem>().FirstOrDefault(r => ((ReviewItem)r.Tag!).Path == selectPath)
                         ?? (list.Items.Count > 0 ? list.Items[0] : null);
            if (select != null)
            {
                // Selected by the list being rebuilt, not by the user: don't open it in App Designer.
                populating = true;
                try { select.Selected = true; }
                finally { populating = false; }
                select.EnsureVisible();
            }
            else ShowSelected();
            UpdateButtons();
            session.Window?.RequestRefresh();
        }

        private void UpdateButtons()
        {
            var item = Selected;
            applyButton.Enabled = !busy && item?.CanApply == true;
            applyButton.Text = item?.Status == ReviewStatus.Applied ? "Apply Again" : "Apply";
            rejectButton.Enabled = !busy && item != null;
            doneButton.Enabled = !busy && item != null;
            doneButton.Text = item != null && item.IsHandled ? "Mark Pending" : "Mark Done";
            applyAllButton.Enabled = !busy && items.Any(i => i.CanApply && i.Status == ReviewStatus.Pending);
            finishButton.Enabled = !busy && items.Any(i => i.IsHandled);
            refreshButton.Enabled = !busy;
            list.Enabled = !busy;
        }

        private void SetBusy(bool value, string? text)
        {
            busy = value;
            UseWaitCursor = value;
            if (text != null) resultLabel.Text = text;
            UpdateButtons();
        }

        private void ShowSelected()
        {
            UpdateButtons();
            var item = Selected;
            if (item == null)
            {
                detailsBox.Text = "";
                diffBox.Clear();
                return;
            }
            string status = item.Status switch
            {
                ReviewStatus.Applied => "Applied: in App Designer's editor. Save it there, then Finish Review reads back what was saved.",
                ReviewStatus.Done => "Done: Finish Review reads back what the database has (definitions) or keeps the file (notes).",
                _ => "",
            };
            string details = string.Join("\n", new[] { status, item.Details() }.Where(t => t.Length > 0));
            detailsBox.Text = (details.Length > 0 ? details : item.Path).Replace("\r\n", "\n").Replace("\n", "\r\n");
            ShowDiff();
            if (item.Status == ReviewStatus.Applied && item.Program != null && !busy && !populating) _ = ShowInAppDesignerAsync(item);
        }

        /// <summary>
        /// Selecting an applied change brings App Designer to it (open at its event, scrolled to the change).
        /// Waits a moment so arrowing through the list only opens where it stops; one open at a time.
        /// </summary>
        private async Task ShowInAppDesignerAsync(ReviewItem item)
        {
            int request = ++showRequest;
            await Task.Delay(350);
            if (request != showRequest || IsDisposed) return;
            await showLock.WaitAsync();
            try
            {
                if (request != showRequest || IsDisposed || busy || Selected != item) return;
                var result = await EditorApplier.ShowAsync(session, item);
                if (IsDisposed) return;
                resultLabel.Text = result.Message;
                // Opening activates App Designer; keep the list usable from the keyboard.
                if (request == showRequest) Activate();
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: showing {item.Path} failed: {ex}");
                if (!IsDisposed) resultLabel.Text = $"Couldn't show it in App Designer: {ex.Message}";
            }
            finally
            {
                showLock.Release();
            }
        }

        private void ShowDiff()
        {
            var item = Selected;
            if (item == null) return;
            int request = ++diffRequest;
            int? context = fullFileCheck.Checked ? null : (int)contextLines.Value;
            Task.Run(() => BuildDiffRtf(ReviewPlanner.BaselineText(session, item.Path), ReviewPlanner.ReadText(session, item.Path), context))
                .ContinueWith(t =>
                {
                    if (IsDisposed || request != diffRequest) return;
                    try
                    {
                        changeLines = t.IsFaulted ? Array.Empty<int>() : t.Result.Changes;
                        if (t.IsFaulted) diffBox.Text = $"Couldn't show the diff: {t.Exception?.InnerException?.Message}";
                        else diffBox.Rtf = t.Result.Rtf;
                        if (!t.IsFaulted && t.Result.FirstChange > 0) ScrollToLine(t.Result.FirstChange);
                        UpdateChangeNavigation();
                    }
                    catch (Exception ex)
                    {
                        diffBox.Text = $"Couldn't show the diff: {ex.Message}";
                    }
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private const int LinesAboveChange = 5;

        /// <summary>Scrolls so the line sits a few lines below the top of the diff (whichever way that is), caret on it.</summary>
        private void ScrollToLine(int line)
        {
            if (line < 0 || line >= diffBox.Lines.Length) return;
            diffBox.SelectionStart = diffBox.GetFirstCharIndexFromLine(line);
            diffBox.SelectionLength = 0;
            int top = (int)SendMessage(diffBox.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
            int wanted = Math.Max(0, line - LinesAboveChange);
            SendMessage(diffBox.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(wanted - top));
        }

        /// <summary>Scrolls to the next (+1) or previous (-1) change after or before the one at the top of the view.</summary>
        private void GoToChange(int direction)
        {
            if (changeLines.Count == 0) return;
            int anchor = (int)SendMessage(diffBox.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero) + LinesAboveChange;
            int target = direction > 0
                ? changeLines.FirstOrDefault(l => l > anchor, -1)
                : changeLines.LastOrDefault(l => l < anchor, -1);
            if (target < 0) return;
            ScrollToLine(target);
            UpdateChangeNavigation();
        }

        /// <summary>Shows the change buttons in full-file mode, with which change is at the top of the view.</summary>
        private void UpdateChangeNavigation()
        {
            bool show = fullFileCheck.Checked;
            prevChangeButton.Visible = nextChangeButton.Visible = changePositionLabel.Visible = show;
            if (!show) return;
            if (changeLines.Count == 0)
            {
                prevChangeButton.Enabled = nextChangeButton.Enabled = false;
                changePositionLabel.Text = "no changes";
                return;
            }
            int anchor = diffBox.IsHandleCreated
                ? (int)SendMessage(diffBox.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero) + LinesAboveChange
                : 0;
            int at = changeLines.Count(l => l <= anchor);   // changes at or above the anchor line
            prevChangeButton.Enabled = changeLines[0] < anchor;
            nextChangeButton.Enabled = changeLines[^1] > anchor;
            changePositionLabel.Text = $"change {Math.Max(1, at)} of {changeLines.Count}";
        }

        private const int EM_GETFIRSTVISIBLELINE = 0x00CE, EM_LINESCROLL = 0x00B6;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private async Task ApplyAsync(IReadOnlyList<ReviewItem> toApply)
        {
            if (busy || toApply.Count == 0) return;
            var applied = new List<string>();
            var failures = new List<string>();
            var state = ReviewState.Load(session.Root);
            try
            {
                for (int i = 0; i < toApply.Count; i++)
                {
                    var item = toApply[i];
                    SetBusy(true, toApply.Count == 1
                        ? $"Putting {item.Program?.Display} into App Designer..."
                        : $"Putting {i + 1} of {toApply.Count} into App Designer: {item.Program?.Display}...");
                    ApplyResult result;
                    try
                    {
                        result = await EditorApplier.ApplyAsync(session, item, Confirm);
                    }
                    catch (Exception ex)
                    {
                        Debug.Log($"CodeAssist: apply of {item.Path} failed: {ex}");
                        result = ApplyResult.Failed(ex.Message);
                    }
                    Debug.Log($"CodeAssist: apply {item.Path}: {result}");
                    if (result.Applied)
                    {
                        applied.Add(item.Path);
                        state.Mark(session.Root, item.Path, ReviewStatus.Applied);
                    }
                    else failures.Add($"{item.Program?.Display ?? item.Path}: {result.Message}");
                }
                if (applied.Count > 0) state.Save(session.Root);
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: recording applied changes failed: {ex}");
                failures.Add($"Recording the applied changes failed: {ex.Message}");
            }
            finally
            {
                SetBusy(false, null);
            }

            string message = applied.Count switch
            {
                0 => "",
                1 => "Applied into App Designer (unsaved). Save it there, then Finish Review. ",
                _ => $"{applied.Count} applied into App Designer (unsaved). Save them there, then Finish Review. ",
            };
            if (failures.Count == 1) message += failures[0];
            else if (failures.Count > 1) message += $"{failures.Count} not applied, first: {failures[0]}";
            foreach (var item in items.Where(i => applied.Contains(i.Path))) item.Status = ReviewStatus.Applied;
            Populate(Selected?.Path);
            resultLabel.Text = message.Trim();
            if (failures.Count > 1)
            {
                using var dialog = new TextViewDialog(string.Join("\r\n\r\n", failures), "Not Applied", Handle);
                dialog.ShowDialog(this);
            }
        }

        private void Reject()
        {
            var item = Selected;
            if (item == null || busy) return;
            string what = item.File.Change == FileChange.Added
                ? $"Delete {item.Path}? The agent created it."
                : $"Put {item.Path} back as it was synced? The agent's version is lost.";
            if (item.Status == ReviewStatus.Applied)
                what += " It's already in App Designer's editor: close that without saving if you don't want it.";
            if (!Confirm(what)) return;
            try
            {
                session.Repository.Revert(item.Path);
                int index = items.IndexOf(item);
                items.Remove(item);
                string? next = items.Count == 0 ? null : items[Math.Min(index, items.Count - 1)].Path;
                Populate(next);
                resultLabel.Text = $"Rejected {item.Path}.";
            }
            catch (Exception ex)
            {
                resultLabel.Text = $"Couldn't reject {item.Path}: {ex.Message}";
            }
        }

        private void ToggleDone()
        {
            var item = Selected;
            if (item == null || busy) return;
            var status = item.IsHandled ? ReviewStatus.Pending : ReviewStatus.Done;
            if (status == ReviewStatus.Done && item.Category == ReviewCategory.Code && item.CanApply &&
                !Confirm($"Mark {item.Program?.Display} done without applying it? Use this when you put it into App Designer by hand."))
                return;
            try
            {
                var state = ReviewState.Load(session.Root);
                state.Mark(session.Root, item.Path, status);
                state.Save(session.Root);
                item.Status = status;
                Populate(item.Path);
            }
            catch (Exception ex)
            {
                resultLabel.Text = $"Couldn't mark {item.Path}: {ex.Message}";
            }
        }

        private async Task FinishAsync()
        {
            if (busy) return;
            var handled = items.Where(i => i.IsHandled).ToList();
            if (handled.Count == 0) return;

            // Unsaved work in App Designer isn't in the database, so it can't be read back.
            SetBusy(true, "Checking App Designer for unsaved changes...");
            var open = await Task.Run(() => session.AppDesigner.GetOpenDefinitions(false, out _));
            SetBusy(false, "");
            var unsaved = open?.Definitions.Where(d => d.Modified && !d.IsProject).Select(d => d.Title).ToList() ?? new List<string>();
            if (unsaved.Count > 0 &&
                !Confirm("These have unsaved changes in App Designer:\r\n\r\n  " + string.Join("\r\n  ", unsaved) +
                         "\r\n\r\nOnly what's saved is read back; an applied change that isn't saved comes back as pending. Finish anyway?"))
                return;

            int pending = items.Count - handled.Count;
            if (!Confirm($"Finish review of {handled.Count} applied or done change(s)? Their code and definitions are read back " +
                         "from the database (what you saved, including any fixes) and become the new baseline. Notes are kept as the agent wrote them." +
                         (pending > 0 ? $" The {pending} pending change(s) stay for later." : "")))
                return;

            ReviewFinisher.Outcome? outcome = null;
            SetBusy(true, "Finishing the review...");
            DialogResult result;
            string? error;
            try
            {
                using var progress = new OperationProgressDialog("Finish Review", dialog =>
                {
                    outcome = ReviewFinisher.Finish(session, items, dialog.Progress, dialog.Token);
                    return Task.CompletedTask;
                }, Handle);
                result = progress.ShowDialog(this);
                error = progress.Error?.Message;
            }
            finally
            {
                SetBusy(false, "");
            }

            string text = result switch
            {
                DialogResult.OK when outcome != null => outcome.Summary(),
                DialogResult.Cancel => "Cancelled: the handled files were put back as the agent left them; nothing was committed.",
                _ => $"Finishing the review failed: {error}. The handled files were put back as the agent left them.",
            };
            if (result == DialogResult.OK)
            {
                // Applied lines are part of the baseline now: stop highlighting them.
                foreach (var editor in session.AppDesigner.Editors.Values.ToList()) editor.CodeAssistBaselines.Clear();
            }
            using (var dialog = new TextViewDialog(text, "Finish Review", Handle))
                dialog.ShowDialog(this);
            await LoadAsync();
        }

        private bool Confirm(string text)
        {
            using var dialog = new MessageBoxDialog(text, "Review Agent Changes", MessageBoxButtons.YesNo, Handle);
            return dialog.ShowDialog(this) == DialogResult.Yes;
        }

        /// <summary>The diff, its first changed line and the first line of each run of changes (lines of the diff box).</summary>
        private sealed record DiffRtf(string Rtf, int FirstChange, IReadOnlyList<int> Changes);

        /// <summary>
        /// Inline diff as RTF with new-file line numbers: the whole file, or the changed lines with
        /// <paramref name="context"/> lines around them.
        /// </summary>
        private static DiffRtf BuildDiffRtf(string baseline, string current, int? context)
        {
            var rtf = new StringBuilder();
            rtf.Append(@"{\rtf1\ansi\deff0{\fonttbl{\f0\fmodern Consolas;}}");
            rtf.Append(@"{\colortbl;\red0\green0\blue0;\red200\green255\blue200;\red255\green205\blue205;\red235\green235\blue245;\red128\green128\blue128;}");
            rtf.Append(@"\f0\fs18 ");

            var diff = new InlineDiffBuilder(new Differ()).BuildDiffModel(baseline, current, ignoreWhitespace: false);
            var lines = diff.Lines.Where(l => l.Type != ChangeType.Imaginary).ToList();
            var show = new bool[lines.Count];
            bool anyChange = false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Type == ChangeType.Unchanged)
                {
                    if (context == null) show[i] = true;
                    continue;
                }
                anyChange = true;
                int around = context ?? 0;
                for (int j = Math.Max(0, i - around); j <= Math.Min(lines.Count - 1, i + around); j++) show[j] = true;
            }

            int written = 0, firstChange = -1;
            void Add(string text, int highlight, int color)
            {
                Line(rtf, text, highlight, color);
                written++;
            }

            if (string.IsNullOrEmpty(baseline)) Add("New file", 4, 1);
            else if (string.IsNullOrEmpty(current)) Add("Deleted", 4, 1);
            if (!anyChange) Add("(no line differs: only line endings or trailing characters changed)", 0, 5);

            bool gap = false, inChange = false;
            var changes = new List<int>();
            int newLine = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Type != ChangeType.Deleted) newLine++;
                if (!show[i])
                {
                    gap = true;
                    continue;
                }
                if (gap)
                {
                    Add($"@@ line {newLine} @@", 4, 5);
                    gap = false;
                    inChange = false;
                }
                if (line.Type != ChangeType.Unchanged && firstChange < 0) firstChange = written;
                if (line.Type != ChangeType.Unchanged && !inChange) changes.Add(written);
                inChange = line.Type != ChangeType.Unchanged;
                switch (line.Type)
                {
                    case ChangeType.Inserted:
                        Add($"{newLine,5} + {line.Text}", 2, 1);
                        break;
                    case ChangeType.Deleted:
                        Add($"      - {line.Text}", 3, 1);
                        break;
                    default:
                        Add($"{newLine,5}   {line.Text}", 0, 1);
                        break;
                }
            }
            return new DiffRtf(rtf.Append('}').ToString(), firstChange, changes);
        }

        private static void Line(StringBuilder rtf, string text, int highlight, int color)
        {
            rtf.Append(highlight > 0 ? $@"\highlight{highlight}" : @"\highlight0");
            rtf.Append($@"\cf{color} ");
            foreach (char c in text)
            {
                switch (c)
                {
                    case '\\': rtf.Append(@"\\"); break;
                    case '{': rtf.Append(@"\{"); break;
                    case '}': rtf.Append(@"\}"); break;
                    case '\t': rtf.Append(@"\tab "); break;
                    default:
                        if (c < 0x80) rtf.Append(c);
                        else rtf.Append($@"\u{(int)(short)c}?");
                        break;
                }
            }
            rtf.Append(@"\highlight0\par").Append('\n');
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Mid-apply App Designer is being driven; let it finish.
            if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            toolTip.Dispose();
            session.Window?.RequestRefresh();
        }
    }
}
