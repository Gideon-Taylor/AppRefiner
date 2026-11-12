using AppRefiner.LiveProject.Recovery;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Lists recovery snapshots (newest first) so the user can pick one to review; used whenever
    /// there's more than one to offer.
    /// </summary>
    public class RecoverySnapshotPickerDialog : Form
    {
        private readonly IntPtr owner;
        private readonly Panel headerPanel = new();
        private readonly ListView list = new();
        private DialogHelper.ModalDialogMouseHandler? mouseHandler;

        public RecoverySnapshot? Selected { get; private set; }

        /// <param name="intro">The sentence above the list.</param>
        /// <param name="cancelText">The dismiss button ("Cancel", or "Ask Me Later" when offered automatically).</param>
        public RecoverySnapshotPickerDialog(IReadOnlyList<RecoverySnapshot> snapshots, string intro, string cancelText, IntPtr owner)
        {
            this.owner = owner;
            InitializeComponent(snapshots, intro, cancelText);
        }

        private void InitializeComponent(IReadOnlyList<RecoverySnapshot> snapshots, string intro, string cancelText)
        {
            SuspendLayout();
            const int width = 700;

            headerPanel.BackColor = Color.FromArgb(50, 50, 60);
            headerPanel.Dock = DockStyle.Top;
            headerPanel.Height = 30;
            headerPanel.Controls.Add(new Label
            {
                Text = "Recover Unsaved Project Changes",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            });

            var summary = new Label
            {
                Location = new Point(20, 42),
                Size = new Size(width - 40, 52),
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point),
                Text = intro,
            };

            list.Location = new Point(20, 98);
            list.Size = new Size(width - 40, 226);
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            list.Columns.Add("Last changed", 150);
            list.Columns.Add("Project", 220);
            list.Columns.Add("Changes", 120);
            list.Columns.Add("How it ended", width - 40 - 150 - 220 - 120 - 24);
            foreach (var s in snapshots)
            {
                int adds = s.Items.Count(i => !i.IsRemoval), removes = s.Items.Count(i => i.IsRemoval);
                var row = new ListViewItem(s.TakenUtc.ToLocalTime().ToString("ddd d MMM, h:mm tt")) { Tag = s };
                row.SubItems.Add(s.ProjectDisplayName);
                row.SubItems.Add(removes == 0 ? $"{adds} added" : adds == 0 ? $"{removes} removed" : $"{adds} added, {removes} removed");
                row.SubItems.Add(s.DescribeEndShort());
                list.Items.Add(row);
            }
            if (list.Items.Count > 0) list.Items[0].Selected = true;
            list.DoubleClick += (s, e) => Finish(true);

            var open = MakeButton("Review...", new Point(width - 20 - 110 - 10 - 100, 336), Color.FromArgb(0, 120, 215));
            var cancel = MakeButton(cancelText, new Point(width - 20 - 110, 336), Color.FromArgb(100, 100, 100));
            cancel.Width = 110;
            open.Click += (s, e) => Finish(true);
            cancel.Click += (s, e) => Finish(false);

            Text = "Recover Unsaved Project Changes";
            ClientSize = new Size(width, 382);
            Controls.Add(headerPanel);
            Controls.Add(summary);
            Controls.Add(list);
            Controls.Add(open);
            Controls.Add(cancel);
            AcceptButton = open;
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

        private static Button MakeButton(string text, Point location, Color color)
        {
            var b = new Button
            {
                Text = text,
                Location = location,
                Size = new Size(100, 30),
                BackColor = color,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        private void Finish(bool open)
        {
            Selected = open && list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag as RecoverySnapshot : null;
            DialogResult = Selected != null ? DialogResult.OK : DialogResult.Cancel;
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
                Finish(false);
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
