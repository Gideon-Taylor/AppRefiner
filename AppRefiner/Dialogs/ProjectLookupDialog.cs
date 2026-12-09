using AppRefiner.Database;
using AppRefiner.Database.Models;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Finds a project by name prefix (PSPROJECTDEFN) and returns the one picked. Searches as you type.
    /// </summary>
    public class ProjectLookupDialog : Form
    {
        private const int MaxRows = 300;

        private readonly IDataManager dataManager;
        private readonly TextBox searchBox = new();
        private readonly ListView results = new();
        private readonly Label statusLabel = new();
        private readonly Button okButton = new();
        private readonly Button cancelButton = new();
        private readonly System.Windows.Forms.Timer searchTimer = new() { Interval = 300 };
        private int searchVersion;

        /// <summary>The project picked; empty if cancelled.</summary>
        public string SelectedProject { get; private set; } = string.Empty;

        public ProjectLookupDialog(IDataManager dataManager, string title, string initial)
        {
            this.dataManager = dataManager;
            InitializeComponent(title);
            searchBox.Text = initial;
            searchBox.SelectionStart = searchBox.Text.Length;
            searchTimer.Tick += async (s, e) =>
            {
                searchTimer.Stop();
                await SearchAsync();
            };
            Shown += async (s, e) =>
            {
                searchBox.Focus();
                await SearchAsync();
            };
        }

        private void InitializeComponent(string title)
        {
            SuspendLayout();
            const int width = 520;
            var font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

            var headerPanel = new Panel { BackColor = Color.FromArgb(50, 50, 60), Dock = DockStyle.Top, Height = 30 };
            var headerLabel = new Label
            {
                Text = title,
                ForeColor = Color.White,
                Font = font,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            headerPanel.Controls.Add(headerLabel);
            headerPanel.MouseDown += DragByHeader;
            headerLabel.MouseDown += DragByHeader;

            var searchLabel = new Label { Text = "Name starts with:", Location = new Point(16, 46), AutoSize = true, Font = font };
            searchBox.Location = new Point(130, 42);
            searchBox.Size = new Size(width - 146, 23);
            searchBox.CharacterCasing = CharacterCasing.Upper;
            searchBox.Font = font;
            searchBox.TextChanged += (s, e) =>
            {
                searchTimer.Stop();
                searchTimer.Start();
            };
            searchBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Down && results.Items.Count > 0)
                {
                    results.Focus();
                    if (results.SelectedIndices.Count == 0) results.Items[0].Selected = true;
                    results.Items[results.SelectedIndices[0]].Focused = true;
                    e.Handled = true;
                }
            };

            results.Location = new Point(16, 74);
            results.Size = new Size(width - 32, 300);
            results.View = View.Details;
            results.FullRowSelect = true;
            results.MultiSelect = false;
            results.HideSelection = false;
            results.Font = font;
            results.Columns.Add("Project", 200);
            results.Columns.Add("Description", width - 32 - 200 - 24);
            results.SelectedIndexChanged += (s, e) => okButton.Enabled = results.SelectedItems.Count > 0;
            results.DoubleClick += (s, e) => Accept();

            statusLabel.Location = new Point(16, 380);
            statusLabel.Size = new Size(width - 32, 20);
            statusLabel.ForeColor = SystemColors.GrayText;
            statusLabel.Font = font;

            Style(okButton, "Select", new Point(width - 16 - 90 - 8 - 90, 406), Color.FromArgb(0, 120, 215));
            Style(cancelButton, "Cancel", new Point(width - 16 - 90, 406), Color.FromArgb(100, 100, 100));
            okButton.Enabled = false;
            okButton.Click += (s, e) => Accept();
            cancelButton.Click += (s, e) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            AcceptButton = okButton;
            CancelButton = cancelButton;

            Text = title;
            ClientSize = new Size(width, 450);
            Controls.AddRange(new Control[] { headerPanel, searchLabel, searchBox, results, statusLabel, okButton, cancelButton });
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(240, 240, 245);
            Padding = new Padding(1);
            ResumeLayout(false);
            PerformLayout();
        }

        private static void Style(Button b, string text, Point location, Color color)
        {
            b.Text = text;
            b.Location = location;
            b.Size = new Size(90, 30);
            b.BackColor = color;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
        }

        private void Accept()
        {
            if (results.SelectedItems.Count == 0) return;
            SelectedProject = results.SelectedItems[0].Text;
            DialogResult = DialogResult.OK;
            Close();
        }

        private async Task SearchAsync()
        {
            string term = searchBox.Text.Trim();
            int version = ++searchVersion;
            if (term.Length == 0)
            {
                results.Items.Clear();
                okButton.Enabled = false;
                statusLabel.Text = "Type the start of a project name.";
                return;
            }
            statusLabel.Text = "Searching...";
            List<OpenTarget> found;
            try
            {
                var options = new OpenTargetSearchOptions
                {
                    EnabledTypes = new HashSet<OpenTargetType> { OpenTargetType.Project },
                    MaxRowsPerType = MaxRows,
                    IDSearchTerm = term,
                };
                found = await Task.Run(() => dataManager.GetOpenTargets(options));
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectLookup: search for {term} failed: {ex.Message}");
                if (version == searchVersion && !IsDisposed) statusLabel.Text = $"Search failed: {ex.Message}";
                return;
            }
            if (version != searchVersion || IsDisposed) return; // a newer search is running

            results.BeginUpdate();
            results.Items.Clear();
            foreach (var target in found.Where(t => t.Type == OpenTargetType.Project)
                         .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            {
                results.Items.Add(new ListViewItem(new[] { target.Name, target.Description }));
            }
            results.EndUpdate();
            if (results.Items.Count > 0)
            {
                // Keep an exact match selected so Enter picks it.
                var exact = results.Items.Cast<ListViewItem>()
                    .FirstOrDefault(i => i.Text.Equals(term, StringComparison.OrdinalIgnoreCase));
                (exact ?? results.Items[0]).Selected = true;
            }
            okButton.Enabled = results.SelectedItems.Count > 0;
            statusLabel.Text = results.Items.Count == 0 ? "No projects start with that."
                : results.Items.Count >= MaxRows ? $"First {MaxRows} matches; type more to narrow it down."
                : $"{results.Items.Count} project(s).";
        }

        private void DragByHeader(object? sender, MouseEventArgs e)
        {
            const int WM_NCLBUTTONDOWN = 0x00A1, HTCAPTION = 2;
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected override void Dispose(bool disposing)
        {
            if (disposing) searchTimer.Dispose();
            base.Dispose(disposing);
        }
    }
}
