using AppRefiner.LiveProject;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Generate Delta Projects: compares two full projects (an earlier and a later release's) and builds
    /// two new projects in App Designer from the difference. BASE gets the items new in the later
    /// project and the items in both whose definition was saved since a date; DEL gets the items only in
    /// the earlier project whose definition is gone, as Delete items. The developer saves each project.
    /// Non-modal, owned by App Designer, on AppRefiner's UI thread.
    /// </summary>
    public class DeltaProjectsWindow : Form
    {
        private readonly AppDesignerProcess appDesigner;
        private readonly IntPtr owner;
        private readonly TextBox earlierBox = new();
        private readonly TextBox laterBox = new();
        private readonly DateTimePicker sincePicker = new();
        private readonly TextBox details = new();
        private readonly CheckBox includeUnknown = new();
        private readonly Label statusLabel = new();
        private readonly Button compareButton = new();
        private readonly Button baseButton = new();
        private readonly Button delButton = new();
        private readonly Button stopButton = new();
        private readonly Button closeButton = new();
        private readonly Button earlierLookup = new();
        private readonly Button laterLookup = new();
        private DeltaPlan? plan;
        private CancellationTokenSource? running;
        /// <summary>The earlier project the date was last filled from; a different one fills it again.</summary>
        private string dateFilledFor = string.Empty;

        public DeltaProjectsWindow(AppDesignerProcess appDesigner, IntPtr owner)
        {
            this.appDesigner = appDesigner;
            this.owner = owner;
            InitializeComponent();
            UpdateButtons();
        }

        private void InitializeComponent()
        {
            SuspendLayout();
            const int width = 700;
            var font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

            var headerPanel = new Panel { BackColor = Color.FromArgb(50, 50, 60), Dock = DockStyle.Top, Height = 30 };
            var headerLabel = new Label
            {
                Text = "Generate Delta Projects",
                ForeColor = Color.White,
                Font = font,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            headerPanel.Controls.Add(headerLabel);
            headerPanel.MouseDown += DragByHeader;
            headerLabel.MouseDown += DragByHeader;

            var caption = new Label
            {
                Text = "Compare two full projects. BASE gets what's new in the later one and what changed since the date; " +
                       "DEL gets what's only in the earlier one and no longer exists, as Delete items.",
                Location = new Point(20, 38),
                Size = new Size(width - 40, 34),
                Font = font,
            };

            var earlierLabel = new Label { Text = "Earlier project:", Location = new Point(20, 82), AutoSize = true, Font = font };
            earlierBox.Location = new Point(120, 78);
            earlierBox.Size = new Size(170, 23);
            earlierBox.CharacterCasing = CharacterCasing.Upper;
            earlierBox.Font = font;
            earlierBox.Leave += async (s, e) => await FillDateAsync();
            LookupButton(earlierLookup, new Point(294, 77), font);
            earlierLookup.Click += async (s, e) =>
            {
                if (Lookup(earlierBox, "Earlier Project")) await FillDateAsync();
            };

            var laterLabel = new Label { Text = "Later project:", Location = new Point(350, 82), AutoSize = true, Font = font };
            laterBox.Location = new Point(450, 78);
            laterBox.Size = new Size(170, 23);
            laterBox.CharacterCasing = CharacterCasing.Upper;
            laterBox.Font = font;
            LookupButton(laterLookup, new Point(624, 77), font);
            laterLookup.Click += (s, e) => Lookup(laterBox, "Later Project");

            var sinceLabel = new Label { Text = "Changed since:", Location = new Point(20, 114), AutoSize = true, Font = font };
            sincePicker.Location = new Point(120, 110);
            sincePicker.Size = new Size(200, 23);
            sincePicker.Format = DateTimePickerFormat.Short;
            sincePicker.Font = font;
            var sinceHelp = new Label
            {
                Text = "Items in both projects saved on or after this date go into BASE. Picking the earlier project sets it to the date that project was last saved.",
                Location = new Point(350, 106),
                Size = new Size(width - 370, 34),
                ForeColor = SystemColors.GrayText,
                Font = font,
            };

            details.Location = new Point(20, 146);
            details.Size = new Size(width - 40, 330);
            details.Multiline = true;
            details.ReadOnly = true;
            details.ScrollBars = ScrollBars.Both;
            details.WordWrap = false;
            details.BackColor = Color.White;
            details.Font = new Font("Consolas", 9F, FontStyle.Regular, GraphicsUnit.Point);
            details.Text = "Start with App Designer on an empty, unsaved project. Compare opens both projects in App Designer to read them.";

            includeUnknown.Text = "Also put items whose type has no update date to check into BASE";
            includeUnknown.Location = new Point(20, 482);
            includeUnknown.AutoSize = true;
            includeUnknown.Font = font;
            includeUnknown.CheckedChanged += (s, e) => ShowPlan();

            statusLabel.Location = new Point(20, 506);
            statusLabel.Size = new Size(width - 40, 38);
            statusLabel.Font = font;

            Style(compareButton, "Compare", new Point(20, 550), 100, Color.FromArgb(0, 120, 215));
            Style(baseButton, "Build BASE", new Point(128, 550), 110, Color.FromArgb(0, 120, 215));
            Style(delButton, "Build DEL", new Point(246, 550), 110, Color.FromArgb(0, 120, 215));
            Style(stopButton, "Stop", new Point(364, 550), 80, Color.FromArgb(100, 100, 100));
            Style(closeButton, "Close", new Point(width - 20 - 90, 550), 90, Color.FromArgb(100, 100, 100));
            compareButton.Click += async (s, e) => await CompareAsync();
            baseButton.Click += async (s, e) => await BuildAsync(isDel: false);
            delButton.Click += async (s, e) => await BuildAsync(isDel: true);
            stopButton.Click += (s, e) => running?.Cancel();
            closeButton.Click += (s, e) => Close();

            var toolTip = new ToolTip();
            toolTip.SetToolTip(compareButton, "Open both projects in App Designer, read them, and check the database for changes and deletions");
            toolTip.SetToolTip(baseButton, "Insert the new and changed items into the empty project open in App Designer");
            toolTip.SetToolTip(delButton, "Insert the gone items, as Delete items, into the empty project open in App Designer");
            toolTip.SetToolTip(stopButton, "Stop after the current item");
            toolTip.SetToolTip(earlierLookup, "Look up a project");
            toolTip.SetToolTip(laterLookup, "Look up a project");

            Text = "Generate Delta Projects";
            ClientSize = new Size(width, 596);
            Controls.AddRange(new Control[]
            {
                headerPanel, caption, earlierLabel, earlierBox, earlierLookup, laterLabel, laterBox, laterLookup, sinceLabel, sincePicker, sinceHelp,
                details, includeUnknown, statusLabel, compareButton, baseButton, delButton, stopButton, closeButton,
            });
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

        private static void LookupButton(Button b, Point location, Font font)
        {
            b.Text = "...";
            b.Location = location;
            b.Size = new Size(28, 25);
            b.Font = font;
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = Color.White;
            b.FlatAppearance.BorderColor = Color.FromArgb(180, 180, 190);
        }

        /// <summary>Opens the project lookup and puts the pick in <paramref name="box"/>; false if cancelled.</summary>
        private bool Lookup(TextBox box, string title)
        {
            if (appDesigner.DataManager is not { IsConnected: true } dataManager)
            {
                statusLabel.Text = "Connect AppRefiner to this App Designer's database first.";
                return false;
            }
            using var dialog = new ProjectLookupDialog(dataManager, title, box.Text.Trim());
            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.SelectedProject.Length == 0) return false;
            box.Text = dialog.SelectedProject;
            return true;
        }

        private bool Busy => running != null;

        private void UpdateButtons()
        {
            compareButton.Enabled = !Busy;
            baseButton.Enabled = !Busy && plan != null;
            delButton.Enabled = !Busy && plan != null && plan.Gone.Count > 0;
            stopButton.Enabled = Busy;
            closeButton.Enabled = !Busy;
            earlierBox.Enabled = laterBox.Enabled = sincePicker.Enabled = earlierLookup.Enabled = laterLookup.Enabled = !Busy;
            includeUnknown.Enabled = !Busy && plan != null && plan.Unknown.Count > 0;
        }

        private void ShowPlan()
        {
            if (plan == null) return;
            details.Text = plan.Describe(includeUnknown.Checked).Replace("\r\n", "\n").Replace("\n", "\r\n");
            details.SelectionStart = 0;
            baseButton.Text = $"Build BASE ({plan.BaseItems(includeUnknown.Checked).Count():N0})";
            delButton.Text = $"Build DEL ({plan.Gone.Count:N0})";
        }

        /// <summary>
        /// Sets the date to when the earlier project was last saved, each time a different earlier project
        /// is picked or typed. A date the user changes afterwards stays until the project changes again.
        /// </summary>
        private async Task FillDateAsync()
        {
            string name = earlierBox.Text.Trim();
            if (name.Length == 0 || name.Equals(dateFilledFor, StringComparison.OrdinalIgnoreCase) ||
                appDesigner.DataManager is not { IsConnected: true } dataManager) return;
            try
            {
                bool exists = false;
                var saved = await Task.Run(() => DeltaProjects.ProjectSaved(dataManager, name, out exists));
                if (IsDisposed || !name.Equals(earlierBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return;
                if (!exists)
                {
                    statusLabel.Text = $"There's no project named {name} in this database.";
                    return;
                }
                dateFilledFor = name;
                if (saved is DateTime date)
                {
                    sincePicker.Value = date.Date;
                    statusLabel.Text = $"Changed since: {date:yyyy-MM-dd}, when {name} was last saved.";
                }
                else
                {
                    statusLabel.Text = $"{name} has no last-saved date; pick the date yourself.";
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"DeltaProjects: couldn't read {name}'s save date: {ex.Message}");
            }
        }

        private async Task CompareAsync()
        {
            string earlier = earlierBox.Text.Trim(), later = laterBox.Text.Trim();
            DateTime since = sincePicker.Value.Date;
            if (earlier.Length == 0 || later.Length == 0)
            {
                statusLabel.Text = "Enter both project names.";
                return;
            }
            if (earlier.Equals(later, StringComparison.OrdinalIgnoreCase))
            {
                statusLabel.Text = "The earlier and later projects are the same.";
                return;
            }
            if (appDesigner.DataManager is not { IsConnected: true } dataManager)
            {
                statusLabel.Text = "Connect AppRefiner to this App Designer's database first.";
                return;
            }

            plan = null;
            var progress = new Progress<string>(text => statusLabel.Text = text);
            await RunAsync(async token =>
            {
                IProgress<string> report = progress;
                report.Report("Checking App Designer's project...");
                if (!DeltaProjects.IsBlankSlate(appDesigner, out string problem))
                    return problem + " Then click Compare again.";
                foreach (string project in new[] { earlier, later })
                {
                    DeltaProjects.ProjectSaved(dataManager, project, out bool exists);
                    if (!exists) return $"There's no project named {project} in this database.";
                }

                report.Report($"Opening {earlier} in App Designer to read it...");
                var earlierItems = await DeltaProjects.ReadProjectAsync(appDesigner, earlier, token);
                report.Report($"Opening {later} in App Designer to read it...");
                var laterItems = await DeltaProjects.ReadProjectAsync(appDesigner, later, token);
                var compared = DeltaProjects.Compare(dataManager, earlier, earlierItems, later, laterItems, since, report, token);
                Invoke(() =>
                {
                    plan = compared;
                    includeUnknown.Checked = false;
                    ShowPlan();
                });
                Debug.Log($"DeltaProjects: {earlier} ({earlierItems.Count}) -> {later} ({laterItems.Count}) since {since:yyyy-MM-dd}: " +
                          $"{compared.Added.Count} new, {compared.Changed.Count} changed, {compared.Unknown.Count} unknown, " +
                          $"{compared.Gone.Count} gone, {compared.StillExist.Count} dropped but existing");
                return $"App Designer has {later} open now. Start a new project (File > New > Project; don't save {later}), " +
                       "then click Build BASE.";
            });
        }

        private async Task BuildAsync(bool isDel)
        {
            if (plan == null) return;
            var items = isDel ? plan.Gone.ToList() : plan.BaseItems(includeUnknown.Checked).ToList();
            string name = isDel ? "DEL" : "BASE";
            var progress = new Progress<(int Done, int Total, string Label)>(p =>
                statusLabel.Text = p.Done < p.Total ? $"Inserting {p.Done + 1:N0} of {p.Total:N0}: {p.Label}" : $"Inserted {p.Total:N0} items.");
            DeltaProjects.InsertReport? result = null;
            await RunAsync(async token =>
            {
                if (!DeltaProjects.IsBlankSlate(appDesigner, out string problem))
                    return problem + $" Then click Build {name} again.";
                result = await DeltaProjects.InsertAsync(appDesigner, items,
                    isDel ? _ => DeltaProjects.DeleteAttrs : DeltaProjects.CopyAttrs, progress, token);
                Debug.Log($"DeltaProjects: {name} inserted {result.Inserted} of {items.Count}, {result.Failed.Count} failed, " +
                          $"{result.AddedBesides.Count} added besides{(result.Cancelled ? ", stopped" : "")}");
                int automatic = items.Count(i => !DeltaProjects.IsDocumentPart(i));
                string done = $"{name}: inserted {result.Inserted:N0} of {automatic:N0}" +
                              (result.ByHand.Count > 0 ? $", {result.ByHand.Count:N0} document(s) left for you" : "") +
                              (result.Failed.Count > 0 ? $", {result.Failed.Count:N0} failed" : "") +
                              (result.WrongAction.Count > 0 ? $", {result.WrongAction.Count:N0} with the wrong action" : "") +
                              (result.Cancelled ? " (stopped)" : "") + ". ";
                if (result.Cancelled) return done + "The project isn't saved: start a new project to try again.";
                return done + (isDel
                    ? "Save it as your DEL project (File > Save Project As)."
                    : $"Save it as your BASE project (File > Save Project As), then start a new project and click Build DEL.");
            });

            if (result != null && (result.Failed.Count > 0 || result.AddedBesides.Count > 0 || result.WrongAction.Count > 0 ||
                                   result.ByHand.Count > 0) && !IsDisposed)
            {
                var text = new System.Text.StringBuilder();
                if (result.ByHand.Count > 0)
                {
                    if (isDel)
                    {
                        text.AppendLine($"Documents that are gone ({result.ByHand.Count}). App Designer can't put a document in a project by its keys, " +
                                        "and a gone one can't be inserted from the Documents list either: delete these in the target by hand.");
                    }
                    else
                    {
                        text.AppendLine($"Insert these documents yourself ({result.ByHand.Count}): Insert > Definitions into Project, " +
                                        "Definition: Documents. That adds every part (schema, XML, JSON, HTML) as Copy. " +
                                        "App Designer can't put a document in a project by its keys.");
                    }
                    foreach (string d in result.ByHand) text.AppendLine($"  {d}");
                    text.AppendLine();
                }
                if (result.Failed.Count > 0)
                {
                    text.AppendLine($"Not inserted ({result.Failed.Count}):");
                    foreach (string f in result.Failed) text.AppendLine($"  {f}");
                    text.AppendLine();
                }
                if (result.WrongAction.Count > 0)
                {
                    text.AppendLine($"Not {(isDel ? "Delete" : "Copy")} on the Upgrade tab ({result.WrongAction.Count}); fix these before saving:");
                    foreach (string w in result.WrongAction) text.AppendLine($"  {w}");
                    text.AppendLine();
                }
                if (result.AddedBesides.Count > 0)
                {
                    text.AppendLine($"App Designer added these too ({result.AddedBesides.Count}); remove any you don't want before saving:");
                    foreach (string a in result.AddedBesides) text.AppendLine($"  {a}");
                }
                using var dialog = new TextViewDialog(text.ToString(), $"{name} Project", Handle);
                dialog.ShowDialog(this);
            }
        }

        /// <summary>Runs <paramref name="work"/> off the UI thread with Stop enabled; its result goes in the status line.</summary>
        private async Task RunAsync(Func<CancellationToken, Task<string>> work)
        {
            if (Busy) return;
            running = new CancellationTokenSource();
            UpdateButtons();
            string message;
            try
            {
                var token = running.Token;
                message = await Task.Run(() => work(token));
            }
            catch (OperationCanceledException)
            {
                message = "Stopped.";
            }
            catch (Exception ex)
            {
                Debug.Log($"DeltaProjects: {ex}");
                message = $"Failed: {ex.Message}";
            }
            running.Dispose();
            running = null;
            if (IsDisposed) return;
            statusLabel.Text = message;
            UpdateButtons();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (Busy) e.Cancel = true;
            base.OnFormClosing(e);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private void DragByHeader(object? sender, MouseEventArgs e)
        {
            const int WM_NCLBUTTONDOWN = 0x00A1, HTCAPTION = 2;
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero) WindowHelper.CenterFormOnWindow(this, owner);
            earlierBox.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(100, 100, 120));
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }
}
