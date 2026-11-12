using AppRefiner.LiveProject.Recovery;

namespace AppRefiner.Dialogs
{
    /// <summary>What the user chose in <see cref="ProjectRecoveryDialog"/>.</summary>
    public enum ProjectRecoveryChoice
    {
        /// <summary>Restore the selected items now.</summary>
        Restore,
        /// <summary>Keep the snapshot and ask again the next time App Designer starts.</summary>
        Later,
        /// <summary>Throw the snapshot away.</summary>
        Discard,
    }

    /// <summary>
    /// Offers to put back the unsaved project changes of an App Designer session that went away:
    /// lists each item with what restoring would do (selectable), says which project they go
    /// into, and returns Restore / Later / Discard.
    /// </summary>
    public class ProjectRecoveryDialog : Form
    {
        private readonly IntPtr owner;
        private readonly IReadOnlyList<RecoveryAction> actions;
        private readonly Panel headerPanel = new();
        private readonly ListView list = new();
        private DialogHelper.ModalDialogMouseHandler? mouseHandler;

        public ProjectRecoveryChoice Choice { get; private set; } = ProjectRecoveryChoice.Later;

        /// <param name="snapshot">The session's snapshot.</param>
        /// <param name="actions">One per snapshot item; the user's selection is written back to <see cref="RecoveryAction.Selected"/>.</param>
        /// <param name="target">Where the items will go, e.g. "Opens project X, then ..." (shown under the summary).</param>
        public ProjectRecoveryDialog(RecoverySnapshot snapshot, IReadOnlyList<RecoveryAction> actions, string target, IntPtr owner)
        {
            this.owner = owner;
            this.actions = actions;
            InitializeComponent(snapshot, target);
        }

        private void InitializeComponent(RecoverySnapshot snapshot, string target)
        {
            SuspendLayout();
            const int width = 820;

            headerPanel.BackColor = Color.FromArgb(50, 50, 60);
            headerPanel.Dock = DockStyle.Top;
            headerPanel.Height = 30;
            var headerLabel = new Label
            {
                Text = "Project Recovery",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            headerPanel.Controls.Add(headerLabel);

            DateTime taken = snapshot.TakenUtc.ToLocalTime();
            int adds = snapshot.Items.Count(i => !i.IsRemoval), removes = snapshot.Items.Count(i => i.IsRemoval);
            var summary = new Label
            {
                Location = new Point(20, 42),
                Size = new Size(width - 40, 66),
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point),
                Text =
                    $"Unsaved changes to {(snapshot.IsNamedProject ? "project " + snapshot.ProjectName : "a new project that was never saved")} " +
                    $"({snapshot.Database}, {snapshot.Oprid}): {DescribeCounts(adds, removes)}, last changed {taken:ddd d MMM, h:mm tt}. " +
                    $"{snapshot.DescribeEnd()}\r\n\r\n" +
                    target,
            };

            list.Location = new Point(20, 112);
            list.Size = new Size(width - 40, 300);
            list.View = View.Details;
            list.CheckBoxes = true;
            list.FullRowSelect = true;
            list.GridLines = false;
            list.HideSelection = false;
            list.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            list.Columns.Add("Change", 110);
            list.Columns.Add("Type", 130);
            list.Columns.Add("Definition", 300);
            list.Columns.Add("Notes", width - 40 - 110 - 130 - 300 - 24);
            foreach (var action in actions)
            {
                var row = new ListViewItem(action.KindText)
                {
                    Checked = action.Selected,
                    Tag = action,
                    ForeColor = action.CanApply ? SystemColors.WindowText : SystemColors.GrayText,
                };
                row.SubItems.Add(action.Item.ObjectTypeName.Length > 0 ? action.Item.ObjectTypeName : $"type {action.Item.ObjectType}");
                row.SubItems.Add(action.Item.DisplayName());
                row.SubItems.Add(action.Note);
                list.Items.Add(row);
            }
            // Items with nothing to do can't be ticked.
            list.ItemCheck += (s, e) =>
            {
                if (list.Items[e.Index].Tag is RecoveryAction a && !a.CanApply) e.NewValue = CheckState.Unchecked;
            };

            var restore = MakeButton("Restore Selected", new Point(width - 20 - 140 - 10 - 100 - 10 - 120, 428), 140, Color.FromArgb(0, 120, 215));
            var later = MakeButton("Ask Me Later", new Point(width - 20 - 120 - 10 - 100, 428), 100, Color.FromArgb(100, 100, 100));
            var discard = MakeButton("Discard...", new Point(width - 20 - 120, 428), 120, Color.FromArgb(150, 60, 60));
            restore.Click += (s, e) => Finish(ProjectRecoveryChoice.Restore);
            later.Click += (s, e) => Finish(ProjectRecoveryChoice.Later);
            discard.Click += (s, e) =>
            {
                using var confirm = new MessageBoxDialog(
                    "Discard these unsaved project changes? AppRefiner won't offer them again.",
                    "Discard Project Recovery", MessageBoxButtons.YesNo, Handle);
                if (confirm.ShowDialog(this) == DialogResult.Yes) Finish(ProjectRecoveryChoice.Discard);
            };

            Text = "Project Recovery";
            ClientSize = new Size(width, 474);
            Controls.Add(headerPanel);
            Controls.Add(summary);
            Controls.Add(list);
            Controls.Add(restore);
            Controls.Add(later);
            Controls.Add(discard);
            AcceptButton = restore;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(240, 240, 245);
            Padding = new Padding(1);
            ResumeLayout(false);
            PerformLayout();
        }

        private static Button MakeButton(string text, Point location, int width, Color color)
        {
            var b = new Button
            {
                Text = text,
                Location = location,
                Size = new Size(width, 30),
                BackColor = color,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        private static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

        private static string DescribeCounts(int adds, int removes) => (adds, removes) switch
        {
            ( > 0, 0) => $"{Plural(adds, "item")} added",
            (0, > 0) => $"{Plural(removes, "item")} removed",
            _ => $"{Plural(adds, "item")} added and {Plural(removes, "item")} removed",
        };

        private void Finish(ProjectRecoveryChoice choice)
        {
            Choice = choice;
            if (choice == ProjectRecoveryChoice.Restore)
            {
                foreach (ListViewItem row in list.Items)
                    if (row.Tag is RecoveryAction a) a.Selected = row.Checked && a.CanApply;
            }
            DialogResult = choice == ProjectRecoveryChoice.Later ? DialogResult.Cancel : DialogResult.OK;
            Close();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero) WindowHelper.CenterFormOnWindow(this, owner);
            if (Modal && owner != IntPtr.Zero)
                mouseHandler = new DialogHelper.ModalDialogMouseHandler(this, headerPanel, owner);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(100, 100, 120));
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Finish(ProjectRecoveryChoice.Later);
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            mouseHandler?.Dispose();
            mouseHandler = null;
        }
    }
}
