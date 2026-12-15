using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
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
    /// grouped by type of definition under readable names (<see cref="ReviewNaming"/>), each one's status
    /// (ready, waiting, the agent still working on it...), and a diff against the baseline. The changes
    /// review settled this session are listed on the Applied tab, with their diffs; the In Review tab has the rest.
    /// Apply puts code into an App Designer editor (unsaved) and marks it applied; saving it there reads
    /// it back (<see cref="SaveResync"/>) and it leaves the list. Mark Done settles what was handled by
    /// hand at once (<see cref="ReviewResolver"/>). Reject puts a file back as synced. Nothing needs
    /// finishing: closing the window leaves whatever is still pending in the folder.
    /// </summary>
    public class CodeAssistReviewWindow : Form
    {
        private readonly CodeAssistSession session;
        private readonly IntPtr owner;
        private readonly Label summaryLabel = new();
        private readonly TabControl listTabs = new();
        private readonly TabPage reviewTab = new();
        private readonly TabPage appliedTab = new();
        /// <summary>The changes still in review (in progress, ready, waiting...): the In Review tab.</summary>
        private readonly ListView reviewList = new();
        /// <summary>What review settled this session (<see cref="SettledRows"/>): the Applied tab.</summary>
        private readonly ListView appliedList = new();
        /// <summary>The list on the tab that's showing: selection, the menu and the buttons all go by it.</summary>
        private ListView list => listTabs.SelectedTab == appliedTab ? appliedList : reviewList;
        private IEnumerable<ListView> Lists => new[] { reviewList, appliedList };
        private readonly ReviewDetailsPanel detailsPanel = new();
        private readonly CheckBox fullFileCheck = new();
        private readonly NumericUpDown contextLines = new();
        private readonly Label contextLabel = new();
        private readonly Button prevChangeButton = new();
        private readonly Button nextChangeButton = new();
        private readonly Label changePositionLabel = new();
        private readonly Label tablespaceLabel = new();
        private readonly ComboBox tablespaceBox = new();
        /// <summary>The tablespace list is being filled in code: its selection change isn't the developer's choice.</summary>
        private bool fillingTablespaces;
        /// <summary>A tablespace chosen while planning or an Apply was under way: saved and planned with once that ends.</summary>
        private string? pendingTablespace;
        private IReadOnlyList<int> changeLines = Array.Empty<int>();
        private readonly RichTextBox diffBox = new();
        private readonly Label resultLabel = new();
        private readonly Button applyButton = new();
        private readonly Button rejectButton = new();
        private readonly Button doneButton = new();
        private readonly Button applyReadyButton = new();
        private readonly Button applyAllButton = new();

        /// <summary>
        /// What an Apply takes. Selected: the selected changes, and what follows them, after a confirmation. Ready: only
        /// the changes ready now, in one go. All: the ready ones, then whatever that made ready, round after round, until
        /// nothing more can be applied. Ready and All don't ask first: the button says what they do.
        /// </summary>
        private enum ApplyScope { Selected, Ready, All }
        private readonly Button refreshButton = new();
        private readonly Button closeButton = new();
        private readonly Button requestsButton = new();
        private readonly Button agentButton = new();
        private readonly Button copyListButton = new();
        private Font? italicFont;

        // Status colours (spec 7.3). To read keeps the list's own text colour.
        private static readonly Color ReadyColor = Color.FromArgb(0, 128, 0);
        private static readonly Color AmberColor = Color.FromArgb(138, 83, 0);
        private static readonly Color WaitingColor = Color.FromArgb(179, 38, 30);
        private static readonly Color AgentColor = Color.FromArgb(95, 99, 104);
        private static readonly Color InEditorColor = Color.FromArgb(0, 120, 215);
        private static readonly Color AppliedColor = Color.FromArgb(0, 90, 200);

        private const int NameColumnWidth = 270, StatusColumnWidth = 150;

        /// <summary>A change review settled this session (<see cref="SessionLedger.History"/>), as its row shows it.</summary>
        private sealed record HistoryRow(SessionLedger.SettledEntry Entry, ReviewGroup Group, string Name, FileChange Change);

        /// <summary>The session's settled changes, read with the last plan. The list shows those that aren't a change again.</summary>
        private List<HistoryRow> history = new();
        private bool sizingColumns;

        /// <summary>The session is ending anyway (its window is closing): close without asking.</summary>
        private bool sessionEnding;

        /// <summary>
        /// The End Session button closed review: the session's ledger (its Applied history) is cleared. Closing any other way
        /// (the X, Escape, App Designer going away) ends the live session but keeps the ledger, so Start Session offers Continue.
        /// </summary>
        private bool endRequested;
        private readonly ToolTip toolTip = new();
        private List<ReviewItem> items = new();
        private bool busy;
        /// <summary>
        /// An Apply is under way, from its first question to its last round (including while its confirmation is up, when
        /// <see cref="busy"/> is false): nothing else plans or applies until it ends; its rounds plan through <see cref="LoadCoreAsync"/>.
        /// </summary>
        private bool applying;
        /// <summary>
        /// What review showed of every listed change when the Apply under way started (before its confirmation): each of its
        /// rounds, and the editor applies after them, compare the files with this, not with the stamps of items planned again
        /// in between. Null when no Apply is under way.
        /// </summary>
        private ReviewPins? applyPins;
        /// <summary>When the last plan finished: activation doesn't plan again straight after one (closing a dialog reactivates the window).</summary>
        private DateTime lastPlanned = DateTime.MinValue;
        private bool Blocked => busy || applying;
        /// <summary>The items' submission state is being read again (<see cref="RestampAsync"/>); another change came in meanwhile.</summary>
        private bool restamping, restampAgain;
        /// <summary>A submission change came in while planning or an Apply was under way: stamped once that ends.</summary>
        private bool restampPending;
        private int diffRequest;
        /// <summary>One Open in App Designer at a time.</summary>
        private readonly SemaphoreSlim showLock = new(1, 1);
        private string? initialSelection;
        private string? initialNote;
        /// <summary>
        /// tickets.json or session.json couldn't be read when the session loaded (<see cref="SessionLifecycle.ReadOnlyNotice"/>):
        /// shown on the status line whenever it has nothing else to say. Null when both were read.
        /// </summary>
        private readonly string? storeNotice;

        public CodeAssistReviewWindow(CodeAssistSession session, IntPtr owner, string? select = null, string? note = null)
        {
            this.session = session;
            this.owner = owner;
            initialSelection = select;
            initialNote = note;
            InitializeComponent();
            storeNotice = SessionLifecycle.ReadOnlyNotice(session.Tickets, session.Ledger);
            if (storeNotice != null)
            {
                Debug.Log($"CodeAssist: review for {session.ProjectName}: {storeNotice}");
                // The line is one row high: the whole notice on hover.
                toolTip.SetToolTip(resultLabel, storeNotice);
                // It stays on the status line whatever else is said there: alone in full, else in brief before the message.
                string? brief = SessionLifecycle.ReadOnlyBrief(session.Tickets, session.Ledger);
                bool keeping = false;
                resultLabel.TextChanged += (s, e) =>
                {
                    if (keeping) return;
                    string kept = SessionLifecycle.WithNotice(storeNotice, brief, resultLabel.Text);
                    if (kept == resultLabel.Text) return;
                    keeping = true;
                    try { resultLabel.Text = kept; }
                    finally { keeping = false; }
                };
                resultLabel.Text = storeNotice;
            }
        }

        private void InitializeComponent()
        {
            SuspendLayout();
            Text = $"Review Agent Changes: {session.ProjectName}";
            Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            ClientSize = new Size(1260, 720);
            // Wide enough that the two rows of buttons at the bottom don't run into each other.
            MinimumSize = new Size(1240, 460);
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
            summaryLabel.AutoEllipsis = true;
            summaryLabel.Margin = Padding.Empty;
            layout.Controls.Add(summaryLabel, 0, 0);
            layout.SetColumnSpan(summaryLabel, 2);

            foreach (var each in Lists)
            {
                each.Dock = DockStyle.Fill;
                each.View = View.Details;
                each.FullRowSelect = true;
                each.HideSelection = false;
                each.MultiSelect = true;
                each.ShowGroups = true;
                each.ShowItemToolTips = true;
                each.BorderStyle = BorderStyle.None;
                // The groups (one per type of definition that has rows) are made as the list is filled: Populate.
                each.Columns.Add("Name", NameColumnWidth);
                each.Columns.Add("Status", StatusColumnWidth);
                var sized = each;
                each.ClientSizeChanged += (s, e) => SizeNameColumn(sized);
                // Only the showing list's selection is the one the window acts on.
                each.SelectedIndexChanged += (s, e) => { if (s == list) ShowSelected(); };
            }
            // Applied rows are nice to have but get noisy on a big task: they have a tab of their own.
            reviewTab.Text = "In Review";
            appliedTab.Text = "Applied";
            reviewTab.Controls.Add(reviewList);
            appliedTab.Controls.Add(appliedList);
            listTabs.TabPages.AddRange(new[] { reviewTab, appliedTab });
            listTabs.Dock = DockStyle.Fill;
            listTabs.Margin = new Padding(3);
            listTabs.SelectedIndexChanged += (s, e) =>
            {
                UpdateCopyListTip();
                SizeNameColumn(list);
                ShowSelected();
            };
            toolTip.SetToolTip(listTabs, "In Review: the changes still to settle. Applied: what review settled this session (saved in App Designer and read back, or marked done), with their diffs");
            var menu = new ContextMenuStrip();
            var selectGroup = new ToolStripMenuItem("Select All in This Group");
            var selectAll = new ToolStripMenuItem("Select All", null, (s, e) => SelectRows(list.Items.Cast<ListViewItem>()));
            selectAll.ShortcutKeyDisplayString = "Ctrl+A";
            ListViewGroup? menuGroup = null;
            selectGroup.Click += (s, e) => { if (menuGroup != null) SelectRows(menuGroup.Items.Cast<ListViewItem>()); };
            // A file sent back to the agent, or one that's yours but not in the editor yet: take it over now.
            var fixMyself = new ToolStripMenuItem("Fix It Myself", null, async (s, e) => { if (Selected is { } item) await FixItMyselfAsync(item); });
            // The developer's override: files the agent hasn't submitted as they are now (leftovers, say) become appliable.
            var treatSubmitted = new ToolStripMenuItem("Treat as Submitted", null, async (s, e) => await TreatAsSubmittedAsync());
            // Review opens nothing by itself (not on Apply, not on selecting a row): the developer asks.
            var openInAppDesigner = new ToolStripMenuItem("Open in App Designer", null, async (s, e) => await OpenInAppDesignerAsync());
            var openFolder = new ToolStripMenuItem("Open Containing Folder", null, (s, e) => OpenContainingFolder());
            menu.Items.AddRange(new ToolStripItem[] { openInAppDesigner, openFolder, new ToolStripSeparator(), treatSubmitted, fixMyself, new ToolStripSeparator(), selectGroup, selectAll });
            menu.Opening += (s, e) =>
            {
                var at = list.PointToClient(Cursor.Position);
                menuGroup = list.HitTest(at).Item?.Group;
                selectGroup.Enabled = !Blocked && menuGroup != null;
                selectGroup.Text = menuGroup?.Tag is ReviewGroup group ? $"Select All: {ReviewNaming.GroupTitle(group)}" : "Select All in This Group";
                selectAll.Enabled = !Blocked && list.Items.Count > 0;
                openInAppDesigner.Enabled = !Blocked && CanOpenInAppDesigner();
                openFolder.Enabled = list.SelectedItems.Count == 1 && SelectedPathOrEntry != null;
                fixMyself.Enabled = !Blocked && Selected is { } item && FailureRouting.CanFixMyself(item);
                int unsubmitted = SelectedAll.Count(CanTreatAsSubmitted);
                treatSubmitted.Enabled = !Blocked && unsubmitted > 0;
                treatSubmitted.Text = unsubmitted > 1 ? $"Treat as Submitted ({unsubmitted})" : "Treat as Submitted";
            };
            foreach (var each in Lists)
            {
                each.ContextMenuStrip = menu;
                // Double-click opens the row in App Designer, as the menu does (when there's something to open).
                // With nothing to open, the result line says why (OpenInAppDesignerAsync).
                each.DoubleClick += async (s, e) => { if (!Blocked && list.SelectedItems.Count == 1) await OpenInAppDesignerAsync(); };
            }
            layout.Controls.Add(listTabs, 0, 1);

            var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(8, 0, 0, 0) };
            // The details pane is as tall as its headline needs, from ReviewDetailsPanel.MinHeight to MaxHeight (it says
            // so itself: GetPreferredSize); the diff takes the rest.
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            detailsPanel.Dock = DockStyle.Fill;
            detailsPanel.Margin = new Padding(3);
            detailsPanel.LinkClicked += OnDetailsLink;
            // In a short window the diff keeps most of the column: the pane scrolls sooner.
            right.SizeChanged += (s, e) => detailsPanel.HeightLimit = right.ClientSize.Height * 2 / 5;
            right.Controls.Add(detailsPanel, 0, 0);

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
            // The tablespace a new table record goes in when its record.yaml has none: shown only while such a change is pending.
            tablespaceLabel.Text = "New tables in:";
            tablespaceLabel.AutoSize = true;
            tablespaceLabel.Margin = new Padding(0, 5, 4, 0);
            tablespaceBox.DropDownStyle = ComboBoxStyle.DropDownList;
            tablespaceBox.Width = 130;
            tablespaceBox.Margin = new Padding(0, 1, 16, 0);
            tablespaceLabel.Visible = tablespaceBox.Visible = false;
            tablespaceBox.SelectedIndexChanged += (s, e) =>
            {
                if (fillingTablespaces || tablespaceBox.SelectedItem is not string space) return;
                pendingTablespace = space;
                // While planning or applying, the Apply's own re-plans must keep the tablespace its confirmation showed.
                if (!Blocked) ChoosePendingTablespace();
            };
            toolTip.SetToolTip(tablespaceBox, "Tablespace for new table records whose record.yaml gives none (remembered for this database)");
            // At the front of the row so a narrow window clips the change position, not the choice.
            diffOptions.Controls.AddRange(new Control[] { fullFileCheck, tablespaceLabel, tablespaceBox, contextLabel, contextLines, prevChangeButton,
                nextChangeButton, changePositionLabel });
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
            Style(applyReadyButton, "Apply Ready", new Point(108, y), 125, Color.FromArgb(0, 120, 215));
            Style(applyAllButton, "Apply All", new Point(241, y), 110, Color.FromArgb(0, 120, 215));
            Style(rejectButton, "Reject", new Point(359, y), 100, Color.FromArgb(100, 100, 100));
            Style(doneButton, "Mark Done", new Point(467, y), 120, Color.FromArgb(100, 100, 100));
            applyReadyButton.Click += async (s, e) => await ApplyAsync(ReviewNaming.ApplyAllReady(items), ApplyScope.Ready);
            applyAllButton.Click += async (s, e) => await ApplyAsync(ReviewNaming.ApplyAllReady(items), ApplyScope.All);
            applyButton.Click += async (s, e) =>
            {
                // Waiting managed changes come too: they follow the selected changes they wait on.
                if (list.SelectedItems.Count > 1)
                    await ApplyAsync(SelectedAll.Where(i => i.CanApply || (i.Managed != null && i.Status == ReviewStatus.Pending)).ToList());
                else if (Selected is { } item) await ApplyAsync(new[] { item });
            };
            rejectButton.Click += (s, e) => Reject();
            doneButton.Click += async (s, e) => await MarkDoneAsync();

            Style(closeButton, "End Session", new Point(0, y), 110, Color.FromArgb(100, 100, 100));
            var agent = AgentLauncher.FromSettings();
            Style(agentButton, agent == CodingAgent.None ? "Open Folder" : $"Open in {AgentLauncher.NameOf(agent)}", new Point(0, y), 150,
                Color.FromArgb(100, 100, 100));
            agentButton.Click += (s, e) => session.Window?.LaunchAgent();
            Style(refreshButton, "Check Again", new Point(0, y), 110, Color.FromArgb(100, 100, 100));
            Style(copyListButton, "Copy List", new Point(0, y), 90, Color.FromArgb(100, 100, 100));
            copyListButton.Click += (s, e) => CopyList();
            refreshButton.Click += async (s, e) =>
            {
                session.ForgetTablespaces(); // Check Again reads the tablespace list again too
                await LoadAsync();
            };
            closeButton.Click += (s, e) =>
            {
                // A ledger that couldn't be read isn't ended: say so, and offer to close review (which keeps it).
                if (SessionLifecycle.RefuseEnd(session.Ledger) is { } refusal)
                {
                    Debug.Log($"CodeAssist: End Session for {session.ProjectName} refused (session.json wasn't read); closing keeps the ledger");
                    resultLabel.Text = refusal;
                    if (Blocked || !Confirm(refusal + "\r\n\r\nClose review now?")) return;
                    Close();
                    return;
                }
                endRequested = true;
                Close();
            };
            Style(requestsButton, "Requests", new Point(0, y), 110, Color.FromArgb(100, 100, 100));
            requestsButton.Click += (s, e) => session.Window?.OpenRequests();
            bottom.Controls.AddRange(new Control[] { applyButton, applyReadyButton, applyAllButton, rejectButton, doneButton, copyListButton, refreshButton, requestsButton, agentButton, closeButton });
            bottom.Resize += (s, e) => LayoutRightButtons(bottom);
            layout.Controls.Add(bottom, 0, 2);
            layout.SetColumnSpan(bottom, 2);

            toolTip.SetToolTip(applyButton, "Open the program in App Designer and put the agent's version in its editor, unsaved");
            toolTip.SetToolTip(rejectButton, "Put the file back as it was synced (the agent's version is lost)");
            toolTip.SetToolTip(doneButton, "Handled in App Designer and saved: read it back from the database. Notes are kept as the agent wrote them");
            toolTip.SetToolTip(applyReadyButton, "Apply only the changes that are ready now, without asking. Nothing that waits on them is applied. One you're fixing isn't included: apply it on its own.");
            toolTip.SetToolTip(applyAllButton, "Apply the ready changes, then whatever that makes ready, until nothing more can be applied, without asking. One you're fixing isn't included: apply it on its own.");
            toolTip.SetToolTip(closeButton, "Close review and end the code assist session (the agent's AppRefiner tools stop until the next session)");
            toolTip.SetToolTip(agentButton, "Open the coding agent on the session folder again (if you closed it)");
            toolTip.SetToolTip(refreshButton, "Look for changes and check readiness again (after creating a record a change is waiting for, say)");
            UpdateCopyListTip();

            Controls.Add(layout);
            ResumeLayout(false);
            PerformLayout();
        }

        private void LayoutRightButtons(Panel bottom)
        {
            int x = bottom.ClientSize.Width;
            foreach (var b in new[] { closeButton, agentButton, refreshButton, copyListButton, requestsButton })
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

        /// <summary>The one selected row when it's a change review settled this session (a history row), else null.</summary>
        private SessionLedger.SettledEntry? SelectedEntry => list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag as SessionLedger.SettledEntry : null;

        /// <summary>Every selected change, in list order. History rows aren't changes: nothing is applied, rejected or marked done for them.</summary>
        private List<ReviewItem> SelectedAll => list.SelectedItems.Cast<ListViewItem>().Select(r => r.Tag).OfType<ReviewItem>().ToList();

        /// <summary>The file a row is for, whether it's a change or a history row.</summary>
        private static string? RowPath(ListViewItem row) => row.Tag switch
        {
            ReviewItem item => item.Path,
            SessionLedger.SettledEntry entry => entry.Path,
            _ => null,
        };

        /// <summary>The one selected row's file (a change's or a history row's), to select it again when the list is rebuilt.</summary>
        private string? SelectedPath => list.SelectedItems.Count == 1 ? RowPath(list.SelectedItems[0]) : null;

        /// <summary>The Name column takes the width the Status column leaves, so the list needs no horizontal scroll bar.</summary>
        private void SizeNameColumn(ListView view)
        {
            if (sizingColumns || view.Columns.Count < 2) return;
            sizingColumns = true;
            try
            {
                int width = Math.Max(120, view.ClientSize.Width - view.Columns[1].Width);
                if (view.Columns[0].Width != width) view.Columns[0].Width = width;
            }
            finally { sizingColumns = false; }
        }

        private void SelectRows(IEnumerable<ListViewItem> rows)
        {
            if (Blocked) return;
            list.BeginUpdate();
            try
            {
                var wanted = rows.ToHashSet();
                foreach (ListViewItem row in list.Items) row.Selected = wanted.Contains(row);
            }
            finally
            {
                list.EndUpdate();
            }
            ShowSelected();
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero) WindowHelper.CenterFormOnWindow(this, owner);
            // The agent submits, reports progress and gets files sent back while review is open: what can be applied follows.
            session.Ledger.Changed += OnSubmissionChanged;
            session.Tickets.Changed += OnSubmissionChanged;
            await LoadAsync(initialSelection);
            initialSelection = null;
            if (!string.IsNullOrEmpty(initialNote) && !IsDisposed) resultLabel.Text = initialNote;
            initialNote = null;
        }

        /// <summary>Coming back from App Designer: a program that was waiting because it was open there may be closed now.</summary>
        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (!Blocked && (DateTime.UtcNow - lastPlanned).TotalSeconds >= 1 &&
                (items.Any(i => i.Status != ReviewStatus.Done && i.WaitingOnEditor) || ReviewPlanner.NeedsReplan(items)))
                _ = LoadAsync();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape && !Blocked) Close();
            else if (e.KeyCode == Keys.A && e.Control && list.Focused)
            {
                SelectRows(list.Items.Cast<ListViewItem>());
                e.Handled = e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.F8 && fullFileCheck.Checked)
            {
                GoToChange(e.Shift ? -1 : +1);
                e.Handled = true;
            }
        }

        /// <summary>Reads the changes and checks readiness (database), selecting <paramref name="select"/>, else keeping the selection.</summary>
        public async Task LoadAsync(string? select = null)
        {
            if (Blocked) return;
            await LoadCoreAsync(select);
        }

        /// <summary><see cref="LoadAsync"/> without the Apply guard: an Apply's own rounds plan again through this.</summary>
        private async Task LoadCoreAsync(string? select = null)
        {
            if (busy) return;
            SetBusy(true, "Checking the agent's changes...");
            string? selectedPath = select ?? SelectedPath;
            TablespaceChoices? spaces = null;
            try
            {
                (items, spaces, history) = await Task.Run(() =>
                {
                    var changes = session.Repository.Changes();
                    // A safety net, on a full load only: holds and failure counts of files that aren't changes any more.
                    session.Ledger.Prune(changes.Select(c => c.Path));
                    var planned = ReviewPlanner.Plan(session, changes);
                    return (planned, ReadTablespaceChoices(planned), ReadHistory());
                });
                resultLabel.Text = ""; // a state file that couldn't be read stays (the label's TextChanged)
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: review failed: {ex}");
                resultLabel.Text = $"Couldn't read the changes: {ex.Message}";
            }
            finally
            {
                lastPlanned = DateTime.UtcNow;
                SetBusy(false, null);
            }
            if (IsDisposed) return;
            ShowTablespaces(spaces);
            Populate(selectedPath);
            if (!Blocked) ChoosePendingTablespace();
            RunPendingRestamp();
        }

        /// <summary>
        /// What review settled this session, each with its group, readable name and whether it was new, changed or deleted
        /// (the sync manifest and the repository: any thread). One that can't be read is left out, not a failed load.
        /// </summary>
        private List<HistoryRow> ReadHistory()
        {
            var rows = new List<HistoryRow>();
            var entries = session.Ledger.History();
            if (entries.Count == 0) return rows;
            ProgramPaths? paths = null;
            foreach (var entry in entries)
            {
                try
                {
                    if (paths == null && entry.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase)) paths = new ProgramPaths(session.Root);
                    var (group, name) = ReviewNaming.Describe(entry.Path, null, paths);
                    rows.Add(new HistoryRow(entry, group, name, SessionLedger.ChangeKind(session.Repository, entry)));
                }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: couldn't read the settled change {entry.Path} for review's list: {ex.Message}");
                }
            }
            return rows;
        }

        /// <summary>The history rows the list shows: not a file that is a change again (it shows once, as what it is now).</summary>
        private IEnumerable<HistoryRow> SettledRows() =>
            history.Where(h => !items.Any(i => TicketStore.SamePath(i.Path, h.Entry.Path)));

        /// <summary>The tickets or the session ledger changed (any thread): the items' submission state is read again.</summary>
        private void OnSubmissionChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() => _ = RestampAsync())); }
            catch (InvalidOperationException) { /* closing */ }
        }

        private void RunPendingRestamp()
        {
            if (!restampPending || Blocked || IsDisposed) return;
            restampPending = false;
            _ = RestampAsync();
        }

        /// <summary>
        /// Reads each listed change's submission state again (<see cref="ReviewPlanner.Restamp"/>: tickets, ledger and file
        /// hashes, off the UI thread; no database) and redraws the list, keeping the selection, when any changed: a file the
        /// agent edits after submitting it stops being appliable, one it submits becomes appliable. Not while planning or an
        /// Apply is under way (Apply checks each file again itself): it runs once that ends.
        /// A change whose reviewed content moved has a plan made from the older file (<see cref="ReviewItem.PlanStale"/>).
        /// Once it is submitted (or held) the list is planned again straight away, in the same turn as the stamp, so its
        /// details, its diff and any Apply confirmation are the new file's. While the agent is still working on it nothing
        /// is planned (every save would otherwise read the database and redraw the list): it can't be applied anyway.
        /// </summary>
        private async Task RestampAsync()
        {
            // Called from event handlers and the refresh tick: nothing here may reach the unhandled-exception handler.
            try
            {
                if (IsDisposed) return;
                if (Blocked) { restampPending = true; return; }
                if (restamping) { restampAgain = true; return; }
                restamping = true;
                try
                {
                    do
                    {
                        restampAgain = false;
                        var planned = items;
                        // A copy for the pool thread: Reject removes from the list itself (on this thread, without blocking).
                        var snapshot = planned.ToList();
                        var stamps = await Task.Run(() => ReviewPlanner.ReadStamps(session, snapshot));
                        if (IsDisposed) return;
                        if (!ReferenceEquals(planned, items)) continue; // planned again meanwhile: those stamps are newer
                        if (Blocked) { restampPending = true; return; }
                        bool changed = ReviewPlanner.ApplyStamps(planned, stamps);
                        // Only for a stale change that could otherwise be applied (submitted or held). One the agent is
                        // still working on waits: its submit changes the tickets, which stamps again and lands here.
                        bool stale = ReviewPlanner.NeedsReplan(planned);
                        if (!changed && !stale) continue;
                        var selected = list.SelectedItems.Cast<ListViewItem>().Select(RowPath).Where(p => p != null).Select(p => p!)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        string? first = SelectedPath ?? selected.FirstOrDefault();
                        // A stale plan: plan again now (no await before this, so nothing can be confirmed against the old
                        // one; until the new plan is in, a stale item can't be applied). That redraws the list and the diff.
                        if (stale) await LoadAsync(first);
                        else Populate(first);
                        if (IsDisposed) return;
                        if (selected.Count > 1) SelectRows(list.Items.Cast<ListViewItem>().Where(r => RowPath(r) is { } path && selected.Contains(path)));
                    } while (restampAgain);
                }
                finally
                {
                    restamping = false;
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: reading the changes' submission state failed (retrying next refresh): {ex}");
            }
        }

        /// <summary>Saves a tablespace chosen in the dropdown (remembered for this database) and plans again: the plans show it.</summary>
        private void ChoosePendingTablespace()
        {
            // Still blocked (a plan or Apply under way): keep it pending, so it's saved only when a plan with it actually runs.
            if (pendingTablespace is not { } space || Blocked) return;
            pendingTablespace = null;
            session.ChooseTablespace(space);
            _ = LoadAsync();
        }

        private sealed record TablespaceChoices(IReadOnlyList<(string Name, string DbName)> List, string? Current);

        /// <summary>The tablespace list and current default, when a pending new table record uses the default; else null. Any thread.</summary>
        private TablespaceChoices? ReadTablespaceChoices(List<ReviewItem> planned)
        {
            if (!planned.Any(i => i.Status != ReviewStatus.Done && i.Managed?.UsesDefaultTablespace == true)) return null;
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true) return null;
            try
            {
                return new TablespaceChoices(session.Tablespaces(dataManager), session.DefaultTablespace(dataManager)?.Name);
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't read the tablespaces (PSTBLSPCCAT): {ex.Message}");
                return null;
            }
        }

        /// <summary>Shows the "New tables in" dropdown with <paramref name="choices"/>, or hides it (null or an empty list).</summary>
        private void ShowTablespaces(TablespaceChoices? choices)
        {
            bool show = choices is { List.Count: > 0 };
            tablespaceLabel.Visible = tablespaceBox.Visible = show;
            if (!show) return;
            fillingTablespaces = true;
            try
            {
                var names = choices!.List.Select(t => t.Name).ToArray();
                if (!tablespaceBox.Items.Cast<string>().SequenceEqual(names))
                {
                    tablespaceBox.BeginUpdate();
                    tablespaceBox.Items.Clear();
                    tablespaceBox.Items.AddRange(names);
                    tablespaceBox.EndUpdate();
                }
                tablespaceBox.SelectedItem = choices.Current != null && names.Contains(choices.Current) ? choices.Current : null;
            }
            finally
            {
                fillingTablespaces = false;
            }
        }

        /// <summary>
        /// The folder changed while review is open (the agent is working): re-plan when files were added
        /// to or dropped from the changes, else just redraw the selected diff (its content may have moved on).
        /// </summary>
        public void OnFolderChanged(IReadOnlyList<ChangedFile> changes)
        {
            // Runs on the UI thread from the session window's refresh: nothing here may reach the unhandled-exception handler.
            try
            {
                // Not now (planning, or an Apply): what this refresh would have stamped is stamped once that ends.
                if (Blocked) { restampPending = true; return; }
                var now = changes.Select(c => $"{c.Change}:{c.Path}").ToHashSet(StringComparer.OrdinalIgnoreCase);
                var shown = items.Select(i => $"{i.File.Change}:{i.Path}").ToHashSet(StringComparer.OrdinalIgnoreCase);
                // A change planned while the agent was still writing it is planned again now; so is a submitted one whose
                // file moved on since it was planned (a plan that failed to refresh, or a file written while it was planned).
                if (!now.SetEquals(shown) || items.Any(i => i.BeingWritten) || ReviewPlanner.NeedsReplan(items)) _ = LoadAsync();
                else
                {
                    // A change's content may have moved on; a settled one's diff is between two commits and doesn't.
                    if (Selected != null) ShowDiff();
                    // Same files, but one may have been edited since it was submitted (or submitted since it was planned).
                    _ = RestampAsync();
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: refreshing review failed (retrying next refresh): {ex}");
                session.Window?.RequestRefresh();
            }
        }

        private void Populate(string? selectPath)
        {
            var settled = SettledRows().ToList();
            var described = items.Select(item => (Item: item, Named: ReviewNaming.Describe(item.Path, item, null), Kind: ReviewNaming.StatusKind(item))).ToList();

            var reviewRows = described.Select(d =>
            {
                var (item, named, kind) = d;
                var row = new ListViewItem(new[] { named.Name, item.StatusText })
                {
                    Tag = item,
                    UseItemStyleForSubItems = false,
                    ToolTipText = item.Path + ChangeSuffix(item.File.Change),
                };
                row.SubItems[1].ForeColor = StatusColor(kind);
                if (kind == ReviewNaming.Working)
                {
                    // The agent's to finish: nothing for the developer to do yet, so the whole row steps back.
                    italicFont ??= new Font(reviewList.Font, FontStyle.Italic);
                    row.ForeColor = AgentColor;
                    row.Font = row.SubItems[1].Font = italicFont;
                }
                return (named.Group, kind, row);
            }).ToList();
            var appliedRows = settled.Select(h =>
            {
                var row = new ListViewItem(new[] { h.Name, "Applied" })
                {
                    Tag = h.Entry,
                    UseItemStyleForSubItems = false,
                    ToolTipText = h.Entry.Path + ChangeSuffix(h.Change),
                };
                row.SubItems[1].ForeColor = AppliedColor;
                return (h.Group, kind: ReviewNaming.Applied, row);
            }).ToList();

            Fill(reviewList, reviewRows, selectPath);
            Fill(appliedList, appliedRows, selectPath);
            reviewTab.Text = reviewRows.Count == 0 ? "In Review" : $"In Review ({reviewRows.Count})";
            appliedTab.Text = appliedRows.Count == 0 ? "Applied" : $"Applied ({appliedRows.Count})";

            summaryLabel.Text = ReviewNaming.Summary(described.Select(d => d.Kind).Concat(settled.Select(_ => ReviewNaming.Applied)));
            ShowSelected();
            session.Window?.RequestRefresh();
        }

        /// <summary>
        /// Fills one tab's list with its rows, grouped by type of definition (only the groups that have rows; one the
        /// developer collapsed stays collapsed), and selects <paramref name="selectPath"/> when it's there, else the first row.
        /// </summary>
        private void Fill(ListView view, List<(ReviewGroup Group, string Kind, ListViewItem Row)> rows, string? selectPath)
        {
            view.BeginUpdate();
            try
            {
                var collapsed = view.Groups.Cast<ListViewGroup>().Where(g => g.CollapsedState == ListViewGroupCollapsedState.Collapsed && g.Tag is ReviewGroup)
                    .Select(g => (ReviewGroup)g.Tag!).ToHashSet();
                view.Items.Clear();
                view.Groups.Clear();
                var groups = new Dictionary<ReviewGroup, ListViewGroup>();
                foreach (var group in Enum.GetValues<ReviewGroup>())
                {
                    var kinds = rows.Where(r => r.Group == group).Select(r => r.Kind).ToList();
                    if (kinds.Count == 0) continue;
                    var listGroup = new ListViewGroup(group.ToString(), ReviewNaming.GroupHeader(group, kinds))
                    {
                        Tag = group,
                        CollapsedState = collapsed.Contains(group) ? ListViewGroupCollapsedState.Collapsed : ListViewGroupCollapsedState.Expanded,
                    };
                    view.Groups.Add(listGroup);
                    groups[group] = listGroup;
                }
                foreach (var (group, _, row) in rows)
                {
                    row.Group = groups[group];
                    view.Items.Add(row);
                }
            }
            finally
            {
                view.EndUpdate();
            }
            SizeNameColumn(view);
            var select = (selectPath == null ? null : view.Items.Cast<ListViewItem>().FirstOrDefault(r => RowPath(r) is { } path && TicketStore.SamePath(path, selectPath)))
                         ?? (view.Items.Count > 0 ? view.Items[0] : null);
            if (select != null)
            {
                select.Selected = true;
                select.EnsureVisible();
            }
        }

        /// <summary>The Status column's colour for a kind of status (<see cref="ReviewNaming.StatusKind"/>).</summary>
        private static Color StatusColor(string kind) => kind switch
        {
            ReviewNaming.Ready => ReadyColor,
            ReviewNaming.Warning or ReviewNaming.Fixing => AmberColor,
            ReviewNaming.Waiting => WaitingColor,
            ReviewNaming.Working or ReviewNaming.Returned => AgentColor,
            ReviewNaming.InEditor => InEditorColor,
            ReviewNaming.Applied => AppliedColor,
            ReviewNaming.ToRead => SystemColors.WindowText,
            _ => SystemColors.GrayText, // By hand, Review, Done
        };

        private void UpdateButtons()
        {
            var item = Selected;
            var many = list.SelectedItems.Count > 1 ? SelectedAll : null;
            if (many != null)
            {
                int canApply = many.Count(i => i.CanApply);
                applyButton.Enabled = !Blocked && canApply > 0;
                applyButton.Text = $"Apply ({canApply})";
                rejectButton.Enabled = false;
                int open = many.Count(i => i.Status != ReviewStatus.Done);
                doneButton.Enabled = !Blocked && open > 0;
                doneButton.Text = $"Mark Done ({open})";
            }
            else
            {
                applyButton.Enabled = !Blocked && item?.CanApply == true;
                applyButton.Text = item?.Status == ReviewStatus.Applied ? "Apply Again" : "Apply";
                rejectButton.Enabled = !Blocked && item != null;
                doneButton.Enabled = !Blocked && item != null;
                doneButton.Text = item?.Status == ReviewStatus.Done ? "Mark Pending" : "Mark Done";
            }
            // Counted as they're applied: a ready change the developer is fixing isn't one of them (it's applied on its own).
            // Apply All also counts what is expected to follow (what waits only on changes that are going).
            int allReady = ReviewNaming.ApplyAllReady(items).Count;
            int allFollow = allReady == 0 ? 0 : allReady + ApplyOrder.WillFollow(items, ApplyOrder.ApplyAllScope(items)).Count;
            applyReadyButton.Enabled = !Blocked && allReady > 0;
            applyReadyButton.Text = allReady > 0 ? $"Apply Ready ({allReady})" : "Apply Ready";
            applyAllButton.Enabled = !Blocked && allReady > 0;
            applyAllButton.Text = allReady > 0 ? $"Apply All ({allFollow})" : "Apply All";
            copyListButton.Enabled = !Blocked;
            refreshButton.Enabled = !Blocked;
            tablespaceLabel.Enabled = tablespaceBox.Enabled = !Blocked;
            int openRequests = session.Tickets.OpenRequests().Count;
            requestsButton.Text = openRequests == 0 ? "Requests" : $"Requests ({openRequests})";
            requestsButton.BackColor = openRequests == 0 ? Color.FromArgb(100, 100, 100) : Color.FromArgb(200, 120, 0);
            foreach (var each in Lists) each.Enabled = !Blocked;
        }

        private void SetBusy(bool value, string? text)
        {
            busy = value;
            UseWaitCursor = value;
            if (text != null) resultLabel.Text = text;
            UpdateButtons();
        }

        private static string ChangeSuffix(FileChange change) => change switch { FileChange.Added => " (new)", FileChange.Deleted => " (deleted)", _ => "" };

        /// <summary>
        /// The details pane leads with one headline for the selected row's state (<see cref="ReviewHeadline"/>); everything
        /// else about it is behind its Full plan link (<see cref="FullPlanText(ReviewItem)"/>).
        /// </summary>
        private void ShowSelected()
        {
            UpdateButtons();
            var item = Selected;
            if (SelectedEntry is { } entry)
            {
                var row = history.FirstOrDefault(h => h.Entry == entry);
                // The ticket is in the footer; one that can't be read only leaves the footer out.
                Ticket? settledTicket = null;
                try { settledTicket = entry.TicketId is { } id ? session.Tickets.Get(id) : null; }
                catch (Exception ex) { Debug.Log($"CodeAssist: couldn't read ticket {entry.TicketId} for {entry.Path}: {ex.Message}"); }
                detailsPanel.Show(ReviewHeadline.ForHistory(entry, row == null ? "" : ReviewNaming.GroupTitle(row.Group), row?.Name ?? entry.Path, settledTicket,
                    row == null ? null : ReviewHeadline.BadgeOf(row.Change)));
                ShowDiff();
                return;
            }
            if (item == null)
            {
                // Applied rows in the selection aren't changes: they aren't counted, and nothing is done to them.
                int count = list.SelectedItems.Count > 1 ? SelectedAll.Count : 0;
                string text = count > 0
                    ? $"{count} change{(count == 1 ? "" : "s")} selected. Mark Done settles {(count == 1 ? "it" : "them all")}; Apply puts the ready ones into App Designer. Select one to see its diff."
                    : list.SelectedItems.Count > 1 ? "Only applied changes are selected. There's nothing to apply or mark done: select one to see its diff."
                    : "";
                detailsPanel.Show(text.Length > 0 ? ReviewHeadline.Plain(text) : null);
                diffBox.Clear();
                return;
            }
            var (group, name) = ReviewNaming.Describe(item.Path, item, null);
            Ticket? ticket = null;
            try { ticket = session.Tickets.OpenFor(item.Path); }
            catch (Exception ex) { Debug.Log($"CodeAssist: couldn't read the open ticket for {item.Path}: {ex.Message}"); }
            detailsPanel.Show(ReviewHeadline.For(item, ReviewNaming.GroupTitle(group), name, ticket, DisplayOfListed));
            ShowDiff();
        }

        /// <summary>The readable name of the change at <paramref name="path"/> when it's in the list (so a link can select it), else null.</summary>
        private string? DisplayOfListed(string path) =>
            items.FirstOrDefault(i => TicketStore.SamePath(i.Path, path)) is { } other ? ReviewNaming.Describe(other.Path, other, null).Name : null;

        /// <summary>
        /// Everything review knows about a change, as text: its file, its ticket, where it stands and
        /// <see cref="ReviewItem.Details"/> (the plan, what it waits on, warnings, notes). What the Full plan link shows.
        /// </summary>
        private string FullPlanText(ReviewItem item)
        {
            string status = item.Status switch
            {
                ReviewStatus.Applied => "In App Designer's editor, unsaved. Save it there and AppRefiner reads it back (Mark Done reads it back now).",
                ReviewStatus.Done => "Marked done by an earlier version of review: Mark Pending, then Mark Done to read it back, or Reject.",
                _ => "",
            };
            string formatted = SqlDisplay.AppliesTo(item.Target)
                ? "The diff shows both versions formatted, as the editor shows SQL with Format SQL on (the files aren't)."
                : "";
            string submitted = session.Tickets.OpenFor(item.Path) is { } ticket
                ? $"Submitted by the agent (ticket {ticket.Id}): {ticket.Summary}\nSave it in App Designer or mark it done to accept it; reject to decline (you can say why)."
                : "";
            // The list shows the readable name: the file (and whether it's new or deleted) is said here.
            string file = item.Path + item.File.Change switch { FileChange.Added => " (new file)", FileChange.Deleted => " (deleted)", _ => "" };
            string details = string.Join("\n", new[] { file, submitted, status, item.Details(), formatted }.Where(t => t.Length > 0));
            return details.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        /// <summary>The same for a change review settled this session (a history row).</summary>
        private string FullPlanText(SessionLedger.SettledEntry entry)
        {
            var row = history.FirstOrDefault(h => h.Entry == entry);
            string what = row == null ? entry.Path : $"{ReviewNaming.GroupTitle(row.Group)}: {row.Name}{ChangeSuffix(row.Change)}";
            string how = entry.Outcome == TicketOutcome.AcceptedWithChanges
                ? "saved in App Designer with changes to what the agent wrote"
                : "saved as the agent wrote it, or marked done";
            return $"{what}\r\nApplied {entry.AtUtc.ToLocalTime():g}: {how}.{(entry.TicketId is { } id ? $" Ticket {id}." : "")}" +
                   (entry.Earlier is { Count: > 0 } earlier ? $" Settled {earlier.Count + 1} times this session." : "") +
                   $"\r\n{entry.Path}\r\nThe diff runs from the file before the agent's first change this session to what was read back from the database.";
        }

        /// <summary>A link in the details pane, for the row that is selected now.</summary>
        private async void OnDetailsLink(HeadlineLink link)
        {
            // An event handler: nothing here may reach the unhandled-exception handler.
            try
            {
                if (IsDisposed) return;
                var item = Selected;
                switch (link.Action)
                {
                    case ReviewHeadline.FullPlan:
                        string? plan = item != null ? FullPlanText(item) : SelectedEntry is { } entry ? FullPlanText(entry) : null;
                        if (plan == null) return;
                        using (var dialog = new TextViewDialog(plan, "Full Plan", Handle))
                            dialog.ShowDialog(this);
                        break;
                    case ReviewHeadline.Select:
                        if (!Blocked && link.Argument != null)
                        {
                            // A link names a change in review: show its tab.
                            listTabs.SelectedTab = reviewTab;
                            Populate(link.Argument);
                        }
                        break;
                    case ReviewHeadline.FixItMyself:
                        if (item != null) await FixItMyselfAsync(item);
                        break;
                    case ReviewHeadline.TreatAsSubmitted:
                        await TreatAsSubmittedAsync();
                        break;
                    case ReviewHeadline.CheckAgain:
                        await LoadAsync();
                        break;
                    case ReviewHeadline.OpenInAppDesigner:
                        await OpenInAppDesignerAsync();
                        break;
                    default:
                        Debug.Log($"CodeAssist: review's details pane has no action \"{link.Action}\"");
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: review's details link {link.Action} failed");
                if (!IsDisposed) resultLabel.Text = $"Couldn't do that: {ex.Message}";
            }
        }

        /// <summary>The selected row's file: the change's path, or the history entry's. Null unless one row is selected.</summary>
        private string? SelectedPathOrEntry => Selected?.Path ?? SelectedEntry?.Path;

        /// <summary>
        /// What Open in App Designer opens for the one selected row (<see cref="ReviewOpen"/>), or null: nothing App Designer
        /// can open that's in the database. A history row's definition is read from its path.
        /// </summary>
        private string? OpenTargetOfSelected()
        {
            if (Selected is { } item) return ReviewOpen.TargetFor(item);
            if (SelectedEntry is not { } entry) return null;
            var change = history.FirstOrDefault(h => h.Entry == entry)?.Change ?? FileChange.Modified;
            // The manifest only for a program: the rest is read from the path alone.
            var paths = entry.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase) ? new ProgramPaths(session.Root) : null;
            return ReviewOpen.TargetFor(entry.Path, change, paths);
        }

        private bool CanOpenInAppDesigner()
        {
            try
            {
                return OpenTargetOfSelected() != null;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't tell what {SelectedPathOrEntry} opens in App Designer: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Open in App Designer (the menu, a double-click, the details pane's link): a change in the editor is shown at the
        /// change (<see cref="EditorApplier.ShowAsync"/>); anything else is opened (App Designer's SetOpenTarget). Only when
        /// the developer asks: review opens nothing by itself. Errors go to the result line.
        /// </summary>
        private async Task OpenInAppDesignerAsync()
        {
            if (IsDisposed || Blocked) return;
            // The row as it is now: the selection can change while App Designer opens it.
            var item = Selected;
            var entry = SelectedEntry;
            string? target;
            try
            {
                target = OpenTargetOfSelected();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: couldn't tell what {SelectedPathOrEntry} opens in App Designer");
                resultLabel.Text = $"Couldn't open it in App Designer: {ex.Message}";
                return;
            }
            if (target == null)
            {
                resultLabel.Text = item != null ? ReviewOpen.NothingToOpen(item.File.Change, item.Target != null || item.Managed != null)
                    : ReviewOpen.NothingToOpen(history.FirstOrDefault(h => h.Entry == entry)?.Change ?? FileChange.Modified, false);
                return;
            }
            if (!await showLock.WaitAsync(0))
            {
                resultLabel.Text = "Already opening one in App Designer.";
                return;
            }
            try
            {
                string message;
                if (item is { Status: ReviewStatus.Applied, Target: not null })
                {
                    message = (await EditorApplier.ShowAsync(session, item)).Message;
                }
                else
                {
                    string name = item != null ? ReviewNaming.Describe(item.Path, item, null).Name
                        : history.FirstOrDefault(h => h.Entry == entry)?.Name ?? target;
                    bool opened = await Task.Run(() => session.AppDesigner.SetOpenTarget(target));
                    if (!opened) Debug.Log($"CodeAssist: App Designer didn't take the open of {target}");
                    message = opened ? $"Opened {name} in App Designer." : $"Couldn't open {name} in App Designer: it didn't take the request.";
                    // An open record, page, component or menu holds its PeopleCode: say so when some of that is still to apply.
                    var held = items.Where(i => i.Program != null && i.Status == ReviewStatus.Pending && i.File.Change != FileChange.Deleted && ReviewOpen.Holds(target, i.Program!))
                        .ToList();
                    if (opened && held.Count > 0)
                        message += $" PeopleCode in it is still to apply ({ReviewNaming.Describe(held[0].Path, held[0], null).Name}{(held.Count > 1 ? $" and {held.Count - 1} more" : "")}): it waits until you close it.";
                }
                if (!IsDisposed) resultLabel.Text = message;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: opening {target} in App Designer failed");
                if (!IsDisposed) resultLabel.Text = $"Couldn't open it in App Designer: {ex.Message}";
            }
            finally
            {
                showLock.Release();
            }
        }

        /// <summary>Open Containing Folder: Explorer with the row's file selected, or its nearest folder that's there (a delete).</summary>
        private void OpenContainingFolder()
        {
            if (SelectedPathOrEntry is not { } path) return;
            try
            {
                using var explorer = System.Diagnostics.Process.Start("explorer.exe", ReviewOpen.ExplorerArguments(session.Root, path));
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: opening the folder of {path} failed");
                resultLabel.Text = $"Couldn't open the folder: {ex.Message}";
            }
        }

        private void ShowDiff()
        {
            var item = Selected;
            var entry = SelectedEntry;
            if (item == null && entry == null) return;
            int request = ++diffRequest;
            int? context = fullFileCheck.Checked ? null : (int)contextLines.Value;
            // SQL as the editor shows it when Format SQL is on, so layout differences don't hide the change.
            bool formatSql = item != null && SqlDisplay.AppliesTo(item.Target);
            Task.Run(() =>
                {
                    if (item == null)
                    {
                        // A settled change: from before the agent's first change this session to what was read back.
                        var (before, after) = SessionHistory.DiffTexts(session, entry!);
                        return BuildDiffRtf(before, after, context);
                    }
                    string baseline = ReviewPlanner.BaselineText(session, item.Path);
                    // Still being written by the agent: no diff yet (and no exception), the next refresh shows it.
                    if (AgentFiles.TryRead(ProjectSync.SyncPaths.Absolute(session.Root, item.Path), out var bytes) == AgentFileRead.Busy)
                        return (DiffRtf?)null;
                    string current = bytes == null ? string.Empty : ReviewPlanner.Decode(bytes);
                    if (formatSql)
                    {
                        baseline = SqlDisplay.Format(baseline);
                        current = SqlDisplay.Format(current);
                    }
                    return BuildDiffRtf(baseline, current, context);
                })
                .ContinueWith(t =>
                {
                    if (IsDisposed || request != diffRequest) return;
                    try
                    {
                        if (!t.IsFaulted && t.Result == null)
                        {
                            changeLines = Array.Empty<int>();
                            diffBox.Text = "The agent is still writing this file. The diff shows when it's done.";
                            UpdateChangeNavigation();
                            session.Window?.RequestRefresh();
                            return;
                        }
                        changeLines = t.IsFaulted ? Array.Empty<int>() : t.Result!.Changes;
                        if (t.IsFaulted) diffBox.Text = $"Couldn't show the diff: {t.Exception?.InnerException?.Message}";
                        else diffBox.Rtf = t.Result!.Rtf;
                        if (!t.IsFaulted && t.Result!.FirstChange > 0) ScrollToLine(t.Result.FirstChange);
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

        /// <summary>
        /// Applies <paramref name="toApply"/>: managed changes in dependency rounds (a selected change that waits on another
        /// selected change follows it), then editor-backed ones. <paramref name="scope"/>: see <see cref="ApplyScope"/>.
        /// </summary>
        private async Task ApplyAsync(IReadOnlyList<ReviewItem> toApply, ApplyScope scope = ApplyScope.Selected)
        {
            if (Blocked || toApply.Count == 0) return;
            applying = true;
            // The stamps are frozen from here (no restamp while applying): this is what the confirmation is about.
            applyPins = ReviewPins.Capture(items);
            UpdateButtons();
            try
            {
                await ApplyCoreAsync(toApply, scope);
            }
            finally
            {
                applying = false;
                applyPins = null;
                if (!IsDisposed)
                {
                    UpdateButtons();
                    ChoosePendingTablespace();
                    RunPendingRestamp();
                }
            }
        }

        /// <summary>The content an Apply under way compares <paramref name="item"/>'s file with: what was listed when it started, else the item's own stamp.</summary>
        private ReviewPin PinOf(ReviewItem item) => applyPins?.For(item) ?? item.Reviewed;

        private async Task ApplyCoreAsync(IReadOnlyList<ReviewItem> toApply, ApplyScope scope)
        {
            if (toApply.Any(i => i.Managed != null))
            {
                await ApplyManagedAsync(toApply.Where(i => i.Managed != null).ToList(), scope);
                if (IsDisposed) return;
                // Definitions first: what the code goes into may only exist now, so plan the rest again.
                var rest = toApply.Where(i => i.Managed == null).Select(i => i.Path).ToList();
                // Apply All also takes code the definitions just made ready.
                toApply = scope == ApplyScope.All
                    ? ReviewNaming.ApplyAllReady(items).Where(i => i.Managed == null && applyPins?.Has(i.Path) == true).ToList()
                    : items.Where(i => rest.Contains(i.Path) && i.CanApply).ToList();
                if (toApply.Count == 0) return;
            }
            var applied = new List<string>();
            var failures = new List<string>();
            var notes = new List<string>();
            var state = ReviewState.Load(session.Root);
            try
            {
                for (int i = 0; i < toApply.Count; i++)
                {
                    var item = toApply[i];
                    SetBusy(true, toApply.Count == 1
                        ? $"Putting {item.Target?.Display} into App Designer..."
                        : $"Putting {i + 1} of {toApply.Count} into App Designer: {item.Target?.Display}...");
                    ApplyResult result;
                    try
                    {
                        result = await EditorApplier.ApplyAsync(session, item, Confirm, PinOf(item));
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
                        try
                        {
                            if (await RecordEditorApplyAsync(item, result, state) is { } note) notes.Add(note);
                        }
                        catch (AgentFileBusyException ex)
                        {
                            applied.Remove(item.Path);
                            // In the editor, but the agent is writing the file again: it stays pending (the mark would be stale
                            // anyway); the rest go on, and the items already recorded keep their marks.
                            Debug.Log($"CodeAssist: {item.Path} applied but not recorded: {ex.Message}");
                            failures.Add($"{item.Target?.Display ?? item.Path}: put into App Designer, but the agent is writing {Path.GetFileName(ex.FilePath)} again, so it stays pending: apply it again once it's done.");
                        }
                    }
                    else
                    {
                        // A refusal that names the change already (not submitted any more) isn't named twice.
                        string name = item.Target?.Display ?? item.Path;
                        failures.Add(result.Message.StartsWith(name + ": ", StringComparison.Ordinal) ? result.Message : $"{name}: {result.Message}");
                    }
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
                1 => "Applied into App Designer (unsaved). Save it there and AppRefiner reads it back. ",
                _ => $"{applied.Count} applied into App Designer (unsaved). Save them there and AppRefiner reads them back. ",
            };
            if (notes.Count > 0) message += string.Join(" ", notes) + " ";
            if (failures.Count == 1) message += failures[0];
            else if (failures.Count > 1) message += $"{failures.Count} not applied, first: {failures[0]}";
            foreach (var item in items.Where(i => applied.Contains(i.Path))) item.Status = ReviewStatus.Applied;
            Populate(SelectedPath);
            resultLabel.Text = message.Trim();
            if (failures.Count > 1)
            {
                using var dialog = new TextViewDialog(string.Join("\r\n\r\n", failures), "Not Applied", Handle);
                dialog.ShowDialog(this);
            }
        }

        /// <summary>
        /// Records a change put into App Designer's editor as Applied (unsaved): marks it, stamps the definition's version
        /// (a later save point counts as a save only if it moved), saves the state, and runs what follows an apply.
        /// Returns a note from <see cref="AppliedChangeHandler"/>, if any.
        /// </summary>
        private async Task<string?> RecordEditorApplyAsync(ReviewItem item, ApplyResult result, ReviewState state)
        {
            state.Mark(session.Root, item.Path, ReviewStatus.Applied);
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected == true && item.Target is { } target)
                state.Marks[item.Path].Stamp = await Task.Run(() => DefinitionStamp.Take(target, dataManager));
            // On disk before anything after the apply can save (the read-back reads it).
            state.Save(session.Root);
            // Marked Applied and saved from here on: a busy file now is a note, not a failure (callers treat busy as "not recorded").
            try
            {
                if (item.Target is { } appliedTarget &&
                    await AppliedChangeHandler.AfterAppliedAsync(new AppliedChange(session, item.Path, appliedTarget, result.Editor)) is { } note)
                    return note;
            }
            catch (AgentFileBusyException ex)
            {
                Debug.Log($"CodeAssist: after applying {item.Path}: {ex.Message}");
                return $"The agent is still writing {Path.GetFileName(ex.FilePath)}; its review state updates on the next refresh.";
            }
            return null;
        }

        /// <summary>
        /// A PeopleCode save that didn't compile: puts the code into App Designer's editor (as an unsaved change), selects
        /// the compiler's range and records it as Applied. Returns the message to show.
        /// </summary>
        private async Task<string> ApplyToEditorAfterCompileErrorAsync(ReviewItem item, ManagedApplyResult result, CompileError compile)
        {
            string display = item.Managed!.Display;
            SetBusy(true, $"{display} doesn't compile: putting it into App Designer's editor...");
            try
            {
                var editorResult = await EditorApplier.ApplyAsync(session, item, Confirm, PinOf(item));
                Debug.Log($"CodeAssist: {item.Path} didn't compile; editor apply: {editorResult}");
                if (!editorResult.Applied)
                    return $"{display} doesn't compile: {compile.Message}. Putting it into the editor failed: {editorResult.Message}";
                string? submitted = result.SubmittedText ?? item.Managed.SubmittedText;
                // A stub's compile offsets don't refer to the text in the editor: the message alone says what's wrong.
                if (!result.NoSelection && editorResult.Editor is { } editor && submitted != null) EditorApplier.SelectCompileError(editor, submitted, compile);
                string? note;
                try { note = await RecordEditorApplyAsync(item, editorResult, ReviewState.Load(session.Root)); }
                catch (AgentFileBusyException ex)
                {
                    Debug.Log($"CodeAssist: {item.Path} put into the editor but not recorded: {ex.Message}");
                    return $"{result.Message} It's in App Designer's editor, but the agent is writing {Path.GetFileName(ex.FilePath)} again, so it stays pending: apply it again once it's done.";
                }
                return $"{result.Message} Save it there once it's fixed; AppRefiner reads it back.{(note != null ? " " + note : "")}";
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: putting {item.Path} into the editor after a compile error failed");
                return $"{display} doesn't compile: {compile.Message}. Putting it into the editor failed: {ex.Message}";
            }
        }

        /// <summary>
        /// One failed managed Apply (an item's, or a cycle member's): <see cref="FailureRouting.Handle"/> decides who gets the
        /// file and records it; this says so in <paramref name="messages"/>. Sent back to the agent, nothing goes into the
        /// editor. The developer's: code that didn't compile goes into the editor with the error selected, as before.
        /// Nobody's (the environment): the result's own message (<paramref name="inCycle"/>: the cycle's message said it).
        /// Returns whether the file was routed, so the list is planned again and the row stops showing Ready.
        /// </summary>
        private async Task<bool> RouteFailedApplyAsync(ReviewItem item, ManagedApplyResult result, bool cycleChangedDatabase, List<string> messages, bool inCycle)
        {
            string display = item.Managed?.Display ?? item.Path;
            FailureDecision decision;
            try
            {
                decision = await Task.Run(() => FailureRouting.Handle(session, item.Path, result, cycleChangedDatabase));
            }
            catch (Exception ex)
            {
                // The tickets or the ledger couldn't be written: the failure stands as it was reported before routing existed.
                Debug.LogException(ex, $"CodeAssist: routing the failed apply of {item.Path} failed");
                decision = new FailureDecision(ApplyFailureCause.Environment, FailureRoute.None, result.Message);
            }
            switch (decision.Route)
            {
                case FailureRoute.Agent:
                    messages.Add($"{display}: didn't apply, sent back to the agent ({decision.Error})");
                    return true;
                case FailureRoute.Developer:
                    if (result.Compile is { } compile)
                    {
                        // Nothing of it was saved: the code goes into the editor with the error selected.
                        messages.Add(await ApplyToEditorAfterCompileErrorAsync(item, result, compile));
                        return true;
                    }
                    if (!inCycle) messages.Add(result.Message);
                    // A class that was created but whose code wasn't saved: its message says to apply it again, which still stands.
                    bool applyAgain = !inCycle && result.ChangedDatabase && !result.SelfCommitted && item.Program != null;
                    messages.Add(applyAgain ? $"{display}: it's yours now (the agent is told to leave it). Apply it again, or use Fix It Myself (right-click it) to put it into App Designer's editor."
                        : item.Program != null ? $"{display}: yours to fix. Fix It Myself (right-click it) puts it into App Designer's editor."
                        : $"{display}: yours to fix in App Designer, then Mark Done");
                    return true;
                default:
                    if (result.Compile is { } unrouted) messages.Add(await ApplyToEditorAfterCompileErrorAsync(item, result, unrouted));
                    else if (!inCycle) messages.Add(result.Message);
                    return false;
            }
        }

        /// <summary>
        /// Fix It Myself (<see cref="FailureRouting.CanFixMyself"/>): the developer takes over a file that was sent back to the
        /// agent (<see cref="FailureRouting.HandToDeveloper"/>: held, the agent is told), and a program goes into App
        /// Designer's editor, recorded as Applied so a save reads it back. A definition is changed by hand, then Mark Done.
        /// A file that is already held is only put into the editor: nothing is counted or announced again. One that changed
        /// under the developer's hold (<see cref="ReviewItem.HoldChanged"/>) is taken as it is now (<see cref="FailureRouting.TakeAsItIs"/>).
        /// </summary>
        private async Task FixItMyselfAsync(ReviewItem item)
        {
            if (Blocked || IsDisposed || !FailureRouting.CanFixMyself(item)) return;
            applying = true;
            applyPins = ReviewPins.Capture(items);
            UpdateButtons();
            string display = item.Target?.Display ?? item.Managed?.Display ?? item.Path;
            string message;
            try
            {
                if (item.Submission != Submission.Held)
                {
                    // The hold vouches for the content review showed: a file that moved on since isn't taken unseen.
                    string? shown = PinOf(item).Sha256;
                    if (item.HoldChanged) await Task.Run(() => FailureRouting.TakeAsItIs(session, item.Path, shown));
                    else
                    {
                        string reason = item.ReturnedDetail is { Length: > 0 } detail ? detail : "taken over by the developer";
                        string? agentText = item.Hold?.AgentText;
                        await Task.Run(() => FailureRouting.HandToDeveloper(session, item.Path, reason, agentText, shown));
                    }
                    item.Hold = session.Ledger.HoldFor(item.Path);
                }
                // Held from here on: the editor apply takes only what is submitted or held.
                item.Submission = Submission.Held;
                if (item.Program == null) message = $"{display}: yours to fix in App Designer, then Mark Done";
                else
                {
                    SetBusy(true, $"Putting {display} into App Designer...");
                    ApplyResult result;
                    try
                    {
                        result = await EditorApplier.ApplyAsync(session, item, Confirm, PinOf(item));
                    }
                    catch (Exception ex)
                    {
                        Debug.Log($"CodeAssist: fix it myself: apply of {item.Path} failed: {ex}");
                        result = ApplyResult.Failed(ex.Message);
                    }
                    Debug.Log($"CodeAssist: fix it myself {item.Path}: {result}");
                    if (!result.Applied)
                        message = $"{display} is yours to fix, but putting it into App Designer's editor failed: {result.Message}";
                    else
                    {
                        try
                        {
                            string? note = await RecordEditorApplyAsync(item, result, ReviewState.Load(session.Root));
                            message = $"{display} is in App Designer's editor (unsaved), yours to fix. Save it there and AppRefiner reads it back.{(note != null ? " " + note : "")}";
                        }
                        catch (AgentFileBusyException ex)
                        {
                            Debug.Log($"CodeAssist: {item.Path} put into the editor but not recorded: {ex.Message}");
                            message = $"{display} is in App Designer's editor, but the agent is writing {Path.GetFileName(ex.FilePath)} again, so it stays pending: use Fix It Myself again once it's done.";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: fix it myself on {item.Path} failed");
                message = $"Couldn't take over {display}: {ex.Message}";
            }
            finally
            {
                SetBusy(false, null);
                applying = false;
                applyPins = null;
                if (!IsDisposed)
                {
                    UpdateButtons();
                    ChoosePendingTablespace();
                    RunPendingRestamp();
                }
            }
            if (IsDisposed) return;
            await LoadAsync(item.Path);
            if (!IsDisposed) resultLabel.Text = message;
        }

        /// <summary>
        /// Definition files AppRefiner applies itself (<see cref="ManagedApplier"/>): asks once, then applies in rounds
        /// (<see cref="ApplyOrder"/>): what's Ready, plan again, what that made Ready, until a round is empty. A change whose
        /// dependency failed (or didn't compile) isn't attempted; anything independent still goes ahead. Classes that import
        /// each other go as one unit. These are saved changes, not editor changes: there's no undo in App Designer.
        /// <paramref name="applyScope"/>: Selected asks first and takes what follows the selection; Ready takes only what is
        /// ready now; All takes the ready ones and keeps going, round after round, while anything more becomes ready.
        /// </summary>
        private async Task ApplyManagedAsync(List<ReviewItem> selected, ApplyScope applyScope)
        {
            // A cycle member can't go without the others: take the whole cycle (an applied member too, say one that went into
            // the editor after it didn't compile), so the confirmation lists every member.
            var scope = ApplyOrder.WithCycles(items, selected.Select(i => i.Path));
            IReadOnlyList<ReviewItem> follow = applyScope switch
            {
                ApplyScope.All => ApplyOrder.WillFollow(items, ApplyOrder.ApplyAllScope(items)),
                ApplyScope.Ready => Array.Empty<ReviewItem>(),
                _ => ApplyOrder.WillFollow(items, scope),
            };
            scope.UnionWith(follow.Select(i => i.Path));
            var readyNow = ApplyOrder.NextRound(items, scope, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (readyNow.Count == 0)
            {
                // Why: the agent hasn't submitted them (or a file they're applied with), or what they wait on isn't selected.
                var scoped = items.Where(i => scope.Contains(i.Path)).ToList();
                int working = scoped.Count(i => !i.IsSubmitted || i.WaitsOnUnsubmitted != null || i.CycleWaitsOnSubmission);
                const string notAmong = "what they wait on, or a class they import each other with (or a program they declare each other's functions with), isn't among them.";
                resultLabel.Text = working == 0 ? "None of these can be applied yet: " + notAmong
                    : working >= scoped.Count ? "None of these can be applied yet: the agent is still working on them, or on a file they're applied with. They can be applied once the agent submits those."
                    : $"None of these can be applied yet: the agent is still working on {working} of them (or on a file they're applied with), and for the rest " + notAmong;
                return;
            }

            int total = readyNow.Count + follow.Count;
            var question = new StringBuilder(total == 1
                ? $"Apply {readyNow[0].Managed!.Display} to the database now?"
                : $"Apply these {total} changes to the database now?");
            // At most 12 changes listed, each with at most 12 of its operations (the dialog scrolls, but it stays readable).
            const int MostListed = 12;
            foreach (var item in readyNow.Take(MostListed))
            {
                question.Append($"\n\n{item.Managed!.Display}:");
                question.Append(ReviewNaming.Bullets(item.Managed.Operations, MostListed));
            }
            if (readyNow.Count > MostListed) question.Append($"\n\n…and {readyNow.Count - MostListed} more ready now.");
            if (follow.Count > 0)
            {
                question.Append("\n\nThen, as what they wait on is applied:");
                question.Append(ReviewNaming.Bullets(follow.Select(i => i.Managed!.Display).ToList(), MostListed));
            }
            question.Append($"\n\nThis saves {(total == 1 ? "it" : "them")} (it isn't an unsaved editor change).");
            if (readyNow.Concat(follow).Any(i => i.Managed!.SavesProgram != null)) question.Append(" PeopleCode that doesn't compile goes into the editor instead.");
            question.Append(" Open App Designer windows on them show the old version: close them first.");
            // What the question lists: before anything runs, each plan is built again and must do the same (Preflight).
            var confirmedPlans = readyNow.ToDictionary(i => i.Path, i => i.Managed!.Fingerprint, StringComparer.OrdinalIgnoreCase);
            // Apply Ready and Apply All say on the button what they do: only a selection is asked about.
            if (applyScope == ApplyScope.Selected && !Confirm(question.ToString())) return;
            // Frozen: every round applies only what the developer just confirmed (a change that becomes Ready for some other
            // reason, or a cycle member outside it, waits for the next Apply), and only as the content it was then (PinOf):
            // a round plans again, and a file the agent changed and submitted again meanwhile would pass as submitted.
            var confirmed = new HashSet<string>(readyNow.Concat(follow).Select(i => i.Path), StringComparer.OrdinalIgnoreCase);

            var messages = new List<string>();
            var logs = new List<string>();
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Never attempted twice in one Apply, whatever the re-plan says: the loop always ends.
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var waitingBefore = items.Where(i => i.Managed != null && i.Readiness == Readiness.Waiting).Select(i => i.Path).ToHashSet();
            string selectPath = readyNow[0].Path;
            int n = 0;

            // Once, before the first change runs: is each listed plan still what Apply would do? Not later: within a round
            // nothing is planned again, so a change's own Apply builds its plan after the earlier ones changed the database.
            SetBusy(true, "Checking the changes again before applying...");
            Dictionary<string, string> refused;
            try
            {
                var listed = readyNow.ToList();
                var pins = listed.ToDictionary(i => i, PinOf);
                refused = await Task.Run(() => ManagedApplier.Preflight(session, listed,
                    i => confirmedPlans.TryGetValue(i.Path, out string? plan) ? plan : null, i => pins.TryGetValue(i, out var pin) ? pin : i.Reviewed));
            }
            catch (Exception ex)
            {
                // Each change's own Apply still checks its file; only this comparison is lost.
                Debug.LogException(ex, "CodeAssist: checking the confirmed plans before applying failed");
                refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                SetBusy(false, null);
            }
            if (IsDisposed) return;
            foreach (var (path, why) in refused)
            {
                Debug.Log($"CodeAssist: {path} not applied: {why}");
                messages.Add(why);
                failed.Add(path);
                attempted.Add(path);
                // A cycle goes whole or not at all.
                if (readyNow.FirstOrDefault(i => i.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.Managed is { CycleWith.Count: > 0 } cyclePlan)
                    foreach (string member in cyclePlan.CycleWith) { failed.Add(member); attempted.Add(member); }
            }
            // The list shows an older plan for those: plan again, so it shows what would be saved now. The rest go ahead.
            if (refused.Count > 0) await LoadCoreAsync(selectPath);
            if (IsDisposed) return;

            while (true)
            {
                // Apply All goes on with whatever is ready now (not only what was expected to follow), as long as it's
                // content review showed when the Apply started (PinOf): a change submitted since waits for the next Apply.
                if (applyScope == ApplyScope.All)
                    confirmed.UnionWith(ApplyOrder.ApplyAllScope(items).Where(p => items.FirstOrDefault(i => TicketStore.SamePath(i.Path, p)) is { } i && applyPins?.Has(i.Path) == true));
                var round = ApplyOrder.NextRound(items, confirmed, failed).Where(i => !attempted.Contains(i.Path)).ToList();
                if (round.Count == 0) break;
                bool reload = false;
                try
                {
                    var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in round)
                    {
                        if (done.Contains(item.Path)) continue;
                        if (item.Managed!.CycleWith.Count > 0)
                        {
                            var members = round.Where(r => r.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase) ||
                                                           item.Managed.CycleWith.Contains(r.Path, StringComparer.OrdinalIgnoreCase)).ToList();
                            foreach (var m in members) { done.Add(m.Path); attempted.Add(m.Path); }
                            n += members.Count;
                            string names = string.Join(", ", members.Select(m => m.Managed!.Name));
                            SetBusy(true, $"Applying {names} together ({n} of {Math.Max(n, total)})...");
                            ManagedApplyResult cycleResult;
                            try
                            {
                                cycleResult = await ApplyCycleAsync(members);
                            }
                            catch (Exception ex)
                            {
                                Debug.LogException(ex, $"CodeAssist: applying the cycle {names} failed");
                                cycleResult = new ManagedApplyResult(false, $"{names}: {ex.Message}");
                            }
                            Debug.Log($"CodeAssist: apply cycle {names}: {cycleResult.Applied} {cycleResult.Message}");
                            var memberResults = cycleResult.Members ?? Array.Empty<(string Path, ManagedApplyResult Result)>();
                            reload |= cycleResult.Applied || cycleResult.ChangedDatabase || memberResults.Any(r => r.Result.Applied || r.Result.Compile != null);
                            if (!cycleResult.Applied && cycleResult.Log is { Length: > 0 } cycleLog) logs.Add($"{names}:\r\n{cycleLog.Replace("\n", "\r\n")}");
                            messages.Add(cycleResult.Message);
                            if (!cycleResult.Applied)
                            {
                                // Members saved in full stay applied; the rest failed (what depends on them isn't attempted).
                                failed.UnionWith(members.Where(m => !memberResults.Any(r => r.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase) && r.Result.Applied))
                                    .Select(m => m.Path));
                                // The member whose step failed goes to the agent or the developer by its own cause; the others only
                                // when the cycle left the database partly changed, and then only those left saved or stubbed.
                                var routes = FailureRouting.CycleFailures(cycleResult);
                                foreach (var (path, memberResult, partly) in routes)
                                {
                                    var member = members.FirstOrDefault(m => m.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                                    if (member != null) reload |= await RouteFailedApplyAsync(member, memberResult, partly, messages, inCycle: true);
                                }
                                // Never left out of the editor by routing alone: a compile error that wasn't routed (no outcome) goes in as before.
                                foreach (var (path, memberResult) in memberResults)
                                {
                                    if (memberResult.Compile is not { } memberCompile || routes.Any(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                                    var member = members.FirstOrDefault(m => m.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                                    if (member != null) messages.Add(await ApplyToEditorAfterCompileErrorAsync(member, memberResult, memberCompile));
                                }
                            }
                            continue;
                        }

                        done.Add(item.Path);
                        attempted.Add(item.Path);
                        n++;
                        SetBusy(true, $"Applying {item.Managed.Display}{(total > 1 ? $" ({n} of {Math.Max(n, total)})" : "")}...");
                        ManagedApplyResult result;
                        try
                        {
                            var reviewed = PinOf(item);
                            result = await Task.Run(() => ManagedApplier.ApplyAsync(session, item, reviewed));
                        }
                        catch (Exception ex)
                        {
                            Debug.LogException(ex, $"CodeAssist: applying {item.Path} failed");
                            result = new ManagedApplyResult(false, $"{item.Managed.Display}: {ex.Message}");
                        }
                        bool selfCommittedSettled = false;
                        if (result.SelfCommitted)
                        {
                            // The save committed before a later step failed: the next plan must compare the agent's file with the
                            // definition as it now is (not the old baseline, which would redo what's saved), so re-read the baseline.
                            ResolveResult rebased;
                            try
                            {
                                rebased = await Task.Run(() => ReviewResolver.RebaselineAsync(session, item));
                            }
                            catch (Exception ex)
                            {
                                Debug.LogException(ex, $"CodeAssist: re-reading {item.Path} after its save committed failed");
                                rebased = new ResolveResult(false, $"Couldn't re-read {item.Path} from the database ({ex.Message}): get it again (get_definition) before applying again.");
                            }
                            result = result with { Message = $"{result.Message} {rebased.Message}" };
                            // Re-read first: when that settled it (the save did everything) it isn't a change any more, and
                            // there's nothing to hand to anyone.
                            try
                            {
                                selfCommittedSettled = !await Task.Run(() => session.Repository.Changes().Any(c => TicketStore.SamePath(c.Path, item.Path)));
                            }
                            catch (Exception ex)
                            {
                                Debug.LogException(ex, $"CodeAssist: checking whether {item.Path} is still a change failed");
                                selfCommittedSettled = true; // can't tell: nothing is held
                            }
                        }
                        reload |= result.Applied || result.ChangedDatabase || result.Compile != null;
                        if (!result.Applied && result.Log is { Length: > 0 } log) logs.Add($"{item.Managed.Display}:\r\n{log.Replace("\n", "\r\n")}");
                        if (!result.Applied) failed.Add(item.Path); // what depends on it isn't attempted; the rest goes ahead
                        if (result.Applied || selfCommittedSettled) messages.Add(result.Message);
                        // Back to the agent once, then (or when something was saved, or it isn't the agent's) the developer's.
                        else reload |= await RouteFailedApplyAsync(item, result, cycleChangedDatabase: false, messages, inCycle: false);
                    }
                }
                finally
                {
                    SetBusy(false, null);
                }
                if (IsDisposed) return;
                if (!reload) break; // nothing changed, so a new plan makes nothing else Ready
                await LoadCoreAsync(selectPath);
            }
            if (IsDisposed) return;
            // A record waiting for a field this applied is ready now (outside what was applied).
            int nowReady = items.Count(i => waitingBefore.Contains(i.Path) && !attempted.Contains(i.Path) && i.CanApply && i.Status == ReviewStatus.Pending);
            if (nowReady > 0) messages.Add($"{nowReady} change{(nowReady == 1 ? " that was" : "s that were")} waiting for this {(nowReady == 1 ? "is" : "are")} ready now: apply {(nowReady == 1 ? "it" : "them")} next.");
            int skipped = confirmed.Count(p => !attempted.Contains(p) && items.Any(i => i.Path.Equals(p, StringComparison.OrdinalIgnoreCase) && i.Status == ReviewStatus.Pending));
            if (skipped > 0 && failed.Count > 0)
                messages.Add($"{skipped} change{(skipped == 1 ? "" : "s")} that depend{(skipped == 1 ? "s" : "")} on one that wasn't applied {(skipped == 1 ? "wasn't" : "weren't")} attempted.");
            resultLabel.Text = string.Join(" ", messages);
            // Only when something didn't go: a clean Apply is said on the status line and the list.
            if (failed.Count > 0 || logs.Count > 0)
            {
                using var dialog = new TextViewDialog(string.Join("\r\n\r\n", messages.Concat(logs)), "Apply", Handle);
                dialog.ShowDialog(this);
            }
        }

        /// <summary>
        /// Classes that import each other (<see cref="ApplyOrder.MarkCycles"/>), applied as one unit by <see cref="CycleApplier"/>
        /// (off the UI thread): new classes created empty, all but one saved as a stub, then each in full.
        /// </summary>
        private Task<ManagedApplyResult> ApplyCycleAsync(IReadOnlyList<ReviewItem> members)
        {
            var pins = members.ToDictionary(m => m, PinOf);
            return Task.Run(() => CycleApplier.ApplyAsync(session, members, m => pins.TryGetValue(m, out var pin) ? pin : m.Reviewed));
        }

        private void Reject()
        {
            var item = Selected;
            if (item == null || Blocked) return;
            string what = item.File.Change == FileChange.Added
                ? $"Delete {item.Path}? The agent created it."
                : $"Put {item.Path} back as it was synced? The agent's version is lost.";
            if (item.Status == ReviewStatus.Applied)
                what += " It's already in App Designer's editor: close that without saving if you don't want it.";
            string? reason = null;
            if (session.Tickets.OpenFor(item.Path) is { } ticket)
            {
                // A submitted change: the agent is waiting for the answer, so say why if you like.
                using var prompt = new TextPromptDialog("Decline Change",
                    $"{what}\r\n\r\nThe agent submitted this (ticket {ticket.Id}). Why are you declining it? (optional)", "", Handle);
                if (prompt.ShowDialog(this) != DialogResult.OK) return;
                reason = prompt.Value;
            }
            else if (!Confirm(what)) return;
            try
            {
                session.Repository.Revert(item.Path);
                string why = item.File.Change == FileChange.Added
                    ? "rejected in review: the developer deleted the file you created"
                    : "rejected in review: put back as synced, your version is gone";
                if (!string.IsNullOrWhiteSpace(reason)) why += $". Reason: {reason}";
                session.Notice(new[] { new FileNotice(item.Path, why) });
                session.Tickets.Settle(item.Path, TicketOutcome.Declined, string.IsNullOrWhiteSpace(reason) ? "declined (no reason given)" : reason!);
                // Rejected is no history; the file's hold, failure count and progress note end with it.
                SessionHistory.Released(session, item.Path);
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

        /// <summary>
        /// Settles the change now (<see cref="ReviewResolver"/>): reads it back from the database, or
        /// keeps the agent's file when there's nothing to read back. A Done mark from before (when a
        /// Finish Review step settled marks) goes back to pending instead.
        /// </summary>
        private async Task MarkDoneAsync()
        {
            if (list.SelectedItems.Count > 1)
            {
                await MarkManyDoneAsync(SelectedAll.Where(i => i.Status != ReviewStatus.Done).ToList());
                return;
            }
            var item = Selected;
            if (item == null || Blocked) return;
            if (item.Status == ReviewStatus.Done)
            {
                try
                {
                    var state = ReviewState.Load(session.Root);
                    state.Mark(session.Root, item.Path, ReviewStatus.Pending);
                    state.Save(session.Root);
                    item.Status = ReviewStatus.Pending;
                    Populate(item.Path);
                }
                catch (Exception ex)
                {
                    resultLabel.Text = $"Couldn't mark {item.Path}: {ex.Message}";
                }
                return;
            }

            var mode = ReviewResolver.ModeOf(session, item);
            // On readiness, not on whether it's submitted: unapplied code the agent is still working on is asked about too.
            if (mode == ResolveMode.ReadBack && item.Category == ReviewCategory.Code && item.ReadyToApply && item.Status == ReviewStatus.Pending &&
                !Confirm($"Mark {item.Target?.Display} done without applying it? Use this when you put it into App Designer by hand " +
                         "and saved it: AppRefiner reads what was saved back from the database."))
                return;
            bool note = item.Category == ReviewCategory.Other && !item.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase);
            if (mode == ResolveMode.Accept && (item.IsReference || !note))
            {
                string why = item.IsReference ? "it's in .refs/, which is never applied" : "it isn't a definition AppRefiner synced";
                if (!Confirm($"AppRefiner can't read {item.Path} back from the database ({why}), so marking it done keeps the agent's " +
                             "file as it is and stops listing it. Mark it done?"))
                    return;
            }

            SetBusy(true, mode == ResolveMode.ReadBack ? "Reading it back from the database..." : "");
            ResolveResult result;
            try
            {
                result = await Task.Run(() => ReviewResolver.MarkDoneAsync(session, item));
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: marking {item.Path} done failed: {ex}");
                result = new ResolveResult(false, $"Couldn't mark {item.Path} done: {ex.Message}");
            }
            finally
            {
                SetBusy(false, null);
            }
            if (IsDisposed) return;
            if (result.Resolved) await LoadAsync();
            resultLabel.Text = result.Message;
        }

        /// <summary>Mark Done on a selection: one question for all of them, then settles each (<see cref="ReviewResolver.MarkDoneManyAsync"/>).</summary>
        private async Task MarkManyDoneAsync(List<ReviewItem> selected)
        {
            if (Blocked || selected.Count == 0) return;
            var readBack = selected.Where(i => ReviewResolver.ModeOf(session, i) == ResolveMode.ReadBack).ToList();
            int kept = selected.Count - readBack.Count;
            int notApplied = readBack.Count(i => i.Category == ReviewCategory.Code && i.ReadyToApply && i.Status == ReviewStatus.Pending);
            int unmapped = selected.Count(i => ReviewResolver.ModeOf(session, i) == ResolveMode.Accept &&
                                               (i.IsReference || !(i.Category == ReviewCategory.Other && !i.Path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase))));
            var question = new StringBuilder($"Mark {selected.Count} changes done?");
            if (kept > 0) question.Append($"\n\n{kept} are kept as the agent wrote them (notes, and files AppRefiner can't read back) and stop being listed.");
            if (unmapped > 0) question.Append($" {unmapped} of those look like definitions or .refs/ files that AppRefiner can't read back.");
            if (readBack.Count > 0) question.Append($"\n\n{readBack.Count} are read back from the database; any not saved there yet stay pending.");
            if (notApplied > 0) question.Append($" {notApplied} of those are code not applied yet: mark those done only if you saved them in App Designer by hand.");
            if (!Confirm(question.ToString())) return;

            SetBusy(true, $"Marking {selected.Count} changes done...");
            var progress = new Progress<(int Done, int Total, string Path)>(p => resultLabel.Text = $"Marking done {p.Done + 1} of {p.Total}: {p.Path}");
            List<(ReviewItem Item, ResolveResult Result)> results;
            try
            {
                results = await Task.Run(() => ReviewResolver.MarkDoneManyAsync(session, selected, progress));
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: marking {selected.Count} done failed: {ex}");
                results = new() { (selected[0], new ResolveResult(false, $"Marking them done failed: {ex.Message}")) };
            }
            finally
            {
                SetBusy(false, null);
            }
            if (IsDisposed) return;
            var failed = results.Where(r => !r.Result.Resolved).ToList();
            int resolved = results.Count - failed.Count;
            if (resolved > 0) await LoadAsync(failed.Count > 0 ? failed[0].Item.Path : null);
            resultLabel.Text = failed.Count == 0 ? $"{resolved} marked done."
                : $"{resolved} marked done, {failed.Count} not: {failed[0].Result.Message}";
            if (failed.Count > 1)
            {
                using var dialog = new TextViewDialog(string.Join("\r\n\r\n", failed.Select(f => f.Result.Message)), "Not Marked Done", Handle);
                dialog.ShowDialog(this);
            }
        }

        /// <summary>Not submitted by the agent as it is now (never, or changed since), and readable: what Treat as Submitted takes.</summary>
        private static bool CanTreatAsSubmitted(ReviewItem item) =>
            item.Submission is Submission.NotSubmitted or Submission.ChangedSinceSubmit && item.Status != ReviewStatus.Done && !item.BeingWritten;

        /// <summary>
        /// Treat as Submitted, the developer's override (<see cref="SubmissionGate.TreatAsSubmitted"/>): one ticket for the
        /// selected changes the agent hasn't submitted as they are now, with their current content, so review applies them.
        /// </summary>
        private async Task TreatAsSubmittedAsync()
        {
            if (Blocked || IsDisposed) return;
            var paths = SelectedAll.Where(CanTreatAsSubmitted).Select(i => i.Path).ToList();
            if (paths.Count == 0) return;
            string? select = SelectedPath ?? paths[0];
            string message;
            SetBusy(true, paths.Count == 1 ? "Treating it as submitted..." : $"Treating {paths.Count} changes as submitted...");
            try
            {
                var ticket = await Task.Run(() => SubmissionGate.TreatAsSubmitted(session.Tickets, session.Root, paths, TicketOrigin.Developer,
                    "Treated as submitted by the developer"));
                int taken = ticket?.Files.Count ?? 0;
                message = ticket == null ? "Nothing was treated as submitted: the agent is still writing " + (paths.Count == 1 ? "the file." : "those files.")
                    : $"{taken} change{(taken == 1 ? "" : "s")} treated as submitted (ticket {ticket.Id})." +
                      (taken < paths.Count ? $" {paths.Count - taken} left out: the agent is still writing {(paths.Count - taken == 1 ? "it" : "them")}." : "");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "CodeAssist: treat as submitted failed");
                message = $"Couldn't treat {(paths.Count == 1 ? "it" : "them")} as submitted: {ex.Message}";
            }
            finally
            {
                SetBusy(false, null);
            }
            if (IsDisposed) return;
            await LoadAsync(select);
            if (!IsDisposed) resultLabel.Text = message;
        }

        /// <summary>Whether Copy List also takes the changes still in review: from the In Review tab; the Applied tab copies those only.</summary>
        private bool CopyListTakesPending => listTabs.SelectedTab != appliedTab;

        private void UpdateCopyListTip() => toolTip.SetToolTip(copyListButton, CopyListTakesPending
            ? "Copy this session's applied changes and the ones still in review as text, grouped by type, each as new, changed or deleted (from the Applied tab: the applied ones only)"
            : "Copy this session's applied changes as text, grouped by type, each as new, changed or deleted (from the In Review tab: the ones still in review too)");

        /// <summary>
        /// What Copy List copies: every change review settled this session, and the ones still in review too from the
        /// In Review tab. A settled file the agent has changed again is still an object that was changed in the database:
        /// it's listed as settled (the list itself shows it once, as the change it is now), and not a second time as pending.
        /// </summary>
        private List<(ReviewGroup Group, string Name, FileChange Change)> CopyListRows()
        {
            var rows = history.Select(h => (h.Group, h.Name, h.Change)).ToList();
            if (!CopyListTakesPending) return rows;
            foreach (var item in items)
            {
                if (history.Any(h => TicketStore.SamePath(h.Entry.Path, item.Path))) continue;
                var named = ReviewNaming.Describe(item.Path, item, null);
                rows.Add((named.Group, named.Name, item.File.Change));
            }
            return rows;
        }

        /// <summary>Copy List: <see cref="CopyListRows"/> to the clipboard as plain text (<see cref="ReviewNaming.CopyList"/>).</summary>
        private void CopyList()
        {
            var rows = CopyListRows();
            if (rows.Count == 0)
            {
                resultLabel.Text = CopyListTakesPending ? "Nothing to copy: there are no changes."
                    : "Nothing to copy: nothing has been applied this session yet (copy from the In Review tab to take the changes still in review).";
                return;
            }
            try
            {
                Clipboard.SetText(ReviewNaming.CopyList(rows));
                resultLabel.Text = $"Copied {rows.Count} change{(rows.Count == 1 ? "" : "s")} to the clipboard.";
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: copying the list failed: {ex.Message}");
                resultLabel.Text = $"Couldn't copy the list: {ex.Message}";
            }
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
            if (Blocked && e.CloseReason == CloseReason.UserClosing && !sessionEnding)
            {
                e.Cancel = true;
                endRequested = false;
                base.OnFormClosing(e);
                return;
            }
            // Closing review ends the session: ask first if the agent's changes aren't all handled.
            if (!sessionEnding && e.CloseReason == CloseReason.UserClosing)
            {
                int open = items.Count(i => i.Status != ReviewStatus.Done);
                // End Session also clears the Applied list, so it asks when there's one even with nothing unreviewed; the X
                // and Escape keep the ledger, so they ask only about unreviewed changes, as before.
                string? question = endRequested
                    ? SessionLifecycle.EndConfirmText(open, session.Ledger.History().Count)
                    : open > 0
                        ? $"{open} change(s) from the agent haven't been reviewed. They stay in the folder; the next " +
                          "session for this project will ask what to do with them. End the session?"
                        : null;
                if (question != null && !Confirm(question))
                    e.Cancel = true;
            }
            base.OnFormClosing(e);
            if (e.Cancel) endRequested = false; // after the handlers too: any of them may cancel
        }

        /// <summary>The session window is closing (the session ends anyway): close without asking.</summary>
        public void CloseForSessionEnd()
        {
            sessionEnding = true;
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            // Before FormClosed closes the session window. Unsubscribed first: this window is going, it needn't reload.
            session.Ledger.Changed -= OnSubmissionChanged;
            // End refuses a ledger that couldn't be read (the button already said so; this is the last check).
            if (endRequested && SessionLifecycle.End(session.Ledger) == null)
                Debug.Log($"CodeAssist: session for {session.ProjectName} ended by End Session (ledger cleared)");
            base.OnFormClosed(e);
            session.Tickets.Changed -= OnSubmissionChanged;
            toolTip.Dispose();
            italicFont?.Dispose();
            session.Window?.RequestRefresh();
        }
    }
}
