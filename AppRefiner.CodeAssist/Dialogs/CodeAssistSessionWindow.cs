using AppRefiner.CodeAssist;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// The non-modal window of a code assist session, owned by its App Designer: where the session's
    /// folder is, a live count of the files the coding agent has changed (folder watcher plus git
    /// status against the baseline), and buttons to open the agent, review the changes, or end the
    /// session. Runs on AppRefiner's UI thread; App Designer stays usable while it's open.
    /// </summary>
    public class CodeAssistSessionWindow : Form
    {
        private readonly CodeAssistSession session;
        private readonly IntPtr owner;
        private readonly Panel headerPanel = new();
        private readonly Label statusLabel = new();
        private readonly Label noteLabel = new();
        private readonly ToolTip noteToolTip = new();
        /// <summary>tickets.json or session.json couldn't be read when the session loaded (<see cref="SessionLifecycle.ReadOnlyNotice"/>); else null.</summary>
        private string? storeNotice;
        private readonly ListBox changesList = new();
        private readonly Button launchButton = new();
        private readonly Button reviewButton = new();
        private readonly Button requestsButton = new();
        private readonly Button endButton = new();
        private readonly FileSystemWatcher watcher;
        private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 1000 };
        private volatile bool dirty = true;
        private bool refreshing;
        private List<ChangedFile> changes = new();
        private CodeAssistReviewWindow? review;
        private DefinitionRequestsWindow? requests;
        private bool closing;

        /// <param name="note">One or two lines about the sync that started the session (counts, warnings).</param>
        public CodeAssistSessionWindow(CodeAssistSession session, string note, IntPtr owner)
        {
            this.session = session;
            this.owner = owner;
            InitializeComponent(note);

            watcher = new FileSystemWatcher(session.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            FileSystemEventHandler onChange = (s, e) => OnFolderChanged(e.FullPath);
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += (s, e) => OnFolderChanged(e.FullPath);
            watcher.EnableRaisingEvents = true;

            refreshTimer.Tick += (s, e) => RefreshChanges();
            refreshTimer.Start();
        }

        private void InitializeComponent(string note)
        {
            SuspendLayout();
            const int width = 560;

            headerPanel.BackColor = Color.FromArgb(50, 50, 60);
            headerPanel.Dock = DockStyle.Top;
            headerPanel.Height = 30;
            var headerLabel = new Label
            {
                Text = $"Code Assist Session: {session.ProjectName}",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            headerPanel.Controls.Add(headerLabel);
            // Borderless and non-modal: drag it by the header.
            headerPanel.MouseDown += DragByHeader;
            headerLabel.MouseDown += DragByHeader;

            var folderCaption = new Label
            {
                Text = "Folder for your coding agent:",
                Location = new Point(20, 42),
                Size = new Size(width - 40, 18),
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
            };
            var folderLink = new LinkLabel
            {
                Text = session.Root,
                Location = new Point(20, 60),
                Size = new Size(width - 40 - 70, 18),
                AutoEllipsis = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
            };
            folderLink.LinkClicked += (s, e) => OpenFolder();
            var copyButton = MakeButton("Copy", new Point(width - 20 - 60, 56), 60, Color.FromArgb(100, 100, 100));
            copyButton.Height = 24;
            copyButton.Click += (s, e) =>
            {
                try { Clipboard.SetText(session.Root); } catch (Exception ex) { Debug.Log($"CodeAssist: copy failed: {ex.Message}"); }
            };

            noteLabel.Location = new Point(20, 86);
            noteLabel.Size = new Size(width - 40, 34);
            noteLabel.Font = new Font("Segoe UI", 8.5F, FontStyle.Regular, GraphicsUnit.Point);
            noteLabel.ForeColor = SystemColors.GrayText;
            // A state file that couldn't be read comes first: nothing of this session is saved.
            storeNotice = SessionLifecycle.ReadOnlyNotice(session.Tickets, session.Ledger);
            if (storeNotice != null)
            {
                Debug.Log($"CodeAssist: session window for {session.ProjectName}: {storeNotice}");
                noteLabel.ForeColor = Color.FromArgb(180, 95, 0);
                noteLabel.AutoEllipsis = true;
            }
            ShowNote(note);

            statusLabel.Location = new Point(20, 124);
            statusLabel.Size = new Size(width - 40, 22);
            statusLabel.Font = new Font("Segoe UI", 10F, FontStyle.Bold, GraphicsUnit.Point);
            statusLabel.Text = "Checking for changes...";

            changesList.Location = new Point(20, 150);
            changesList.Size = new Size(width - 40, 140);
            changesList.Font = new Font("Consolas", 9F, FontStyle.Regular, GraphicsUnit.Point);
            changesList.IntegralHeight = false;
            changesList.HorizontalScrollbar = true;

            string agentName = AgentLauncher.NameOf(AgentLauncher.FromSettings());
            launchButton.Text = AgentLauncher.FromSettings() == CodingAgent.None ? "Open Folder" : $"Open in {agentName}";
            StyleButton(launchButton, new Point(20, 304), 150, Color.FromArgb(100, 100, 100));
            launchButton.Click += (s, e) => LaunchAgent();

            StyleButton(requestsButton, new Point(178, 304), 86, Color.FromArgb(100, 100, 100));
            requestsButton.Click += (s, e) => OpenRequests();
            UpdateRequestsButton();

            reviewButton.Text = "Review Changes...";
            StyleButton(reviewButton, new Point(width - 20 - 120 - 10 - 140, 304), 140, Color.FromArgb(0, 120, 215));
            reviewButton.Enabled = false;
            reviewButton.Click += (s, e) => ReviewChanges();

            endButton.Text = "End Session";
            StyleButton(endButton, new Point(width - 20 - 120, 304), 120, Color.FromArgb(100, 100, 100));
            endButton.Click += (s, e) => EndSession();

            Text = $"Code Assist Session: {session.ProjectName}";
            ClientSize = new Size(width, 350);
            Controls.Add(headerPanel);
            Controls.Add(folderCaption);
            Controls.Add(folderLink);
            Controls.Add(copyButton);
            Controls.Add(noteLabel);
            Controls.Add(statusLabel);
            Controls.Add(changesList);
            Controls.Add(launchButton);
            Controls.Add(requestsButton);
            Controls.Add(reviewButton);
            Controls.Add(endButton);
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
            var b = new Button { Text = text };
            StyleButton(b, location, width, color);
            return b;
        }

        private static void StyleButton(Button b, Point location, int width, Color color)
        {
            b.Location = location;
            b.Size = new Size(width, 30);
            b.BackColor = color;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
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

        /// <summary>Shows a status line such as a launch error.</summary>
        public void ShowNote(string text)
        {
            // A state file that couldn't be read stays in the note: alone in full, else in brief before the message.
            noteLabel.Text = SessionLifecycle.WithNotice(storeNotice, SessionLifecycle.ReadOnlyBrief(session.Tickets, session.Ledger), text ?? "");
            if (storeNotice != null) noteToolTip.SetToolTip(noteLabel, storeNotice + (string.IsNullOrEmpty(text) ? "" : "\r\n\r\n" + text));
        }

        /// <summary>Recount the changes on the next tick (review committed or reverted files; .git isn't watched).</summary>
        public void RequestRefresh() => dirty = true;

        /// <summary>
        /// App Designer saved and files were re-read (UI thread): recount, and re-plan review if it's
        /// open, so saved items drop out of it.
        /// </summary>
        public void OnResynced()
        {
            RequestRefresh();
            UpdateRequestsButton();
            if (requests != null && !requests.IsDisposed) requests.Reload();
            if (review != null && !review.IsDisposed) _ = review.LoadAsync();
        }

        /// <summary>Opens review (or brings it forward), selecting <paramref name="select"/> and showing <paramref name="note"/> if given.</summary>
        public void OpenReview(string? select = null, string? note = null)
        {
            if (review != null && !review.IsDisposed)
            {
                review.Activate();
                _ = review.LoadAsync(select);
                return;
            }
            review = new CodeAssistReviewWindow(session, owner, select, note);
            // Review is the session's window: this one stays hidden, and closing review ends the session
            // (review asks first if changes are left unreviewed).
            review.FormClosed += (s, e) =>
            {
                review = null;
                if (!IsDisposed && !closing) Close();
            };
            review.Show(new WindowWrapper(owner));
            Hide();
        }

        /// <summary>Opens the agent's definition requests (or brings them forward), selecting request <paramref name="select"/>.</summary>
        public void OpenRequests(int? select = null)
        {
            if (requests == null || requests.IsDisposed)
            {
                requests = new DefinitionRequestsWindow(session, owner);
                requests.FormClosed += (s, e) => requests = null;
                requests.Show(new WindowWrapper(owner));
            }
            else requests.Activate();
            requests.Reload(select);
            UpdateRequestsButton();
        }

        private void UpdateRequestsButton()
        {
            int open = session.Tickets.OpenRequests().Count;
            requestsButton.Text = open == 0 ? "Requests" : $"Requests ({open})";
            requestsButton.BackColor = open == 0 ? Color.FromArgb(100, 100, 100) : Color.FromArgb(200, 120, 0);
        }

        // Folder watcher events arrive on a pool thread; the timer picks up the flag.
        private void OnFolderChanged(string fullPath)
        {
            string relative = Path.GetRelativePath(session.Root, fullPath).Replace('\\', '/');
            if (relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || relative == ".git" ||
                relative.StartsWith(ProjectSync.SyncPaths.MetaDir + "/", StringComparison.OrdinalIgnoreCase) ||
                AgentFiles.IsTempFile(relative))   // its rename over the real file is what counts
                return;
            dirty = true;
        }

        private void RefreshChanges()
        {
            if (!dirty || refreshing) return;
            dirty = false;
            refreshing = true;
            Task.Run(() =>
            {
                try { return session.Repository.Changes(); }
                catch (Exception ex)
                {
                    Debug.Log($"CodeAssist: reading changes failed: {ex.Message}");
                    return null;
                }
            }).ContinueWith(t =>
            {
                try
                {
                    if (IsDisposed) return;
                    BeginInvoke(() =>
                    {
                        refreshing = false;
                        if (t.Result is not List<ChangedFile> found) return;
                        changes = found;
                        // UI thread: a file the agent is mid-way through writing mustn't take the window down. Try again next tick.
                        try { ShowChanges(); }
                        catch (Exception ex)
                        {
                            Debug.Log($"CodeAssist: showing the changes failed (retrying): {ex}");
                            dirty = true;
                        }
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        private void ShowChanges()
        {
            statusLabel.Text = changes.Count switch
            {
                0 => "No changes yet. Work with your coding agent, then come back to review.",
                1 => "1 file changed by the agent",
                _ => $"{changes.Count} files changed by the agent",
            };
            changesList.BeginUpdate();
            changesList.Items.Clear();
            foreach (var change in changes)
            {
                string mark = change.Change switch { FileChange.Added => "+", FileChange.Deleted => "-", _ => "~" };
                changesList.Items.Add($"{mark} {change.Path}");
            }
            changesList.EndUpdate();
            reviewButton.Enabled = changes.Count > 0;
            // Review is usually open while the agent works: keep it current.
            if (review != null && !review.IsDisposed) review.OnFolderChanged(changes);
        }

        /// <summary>Opens the coding agent on the session folder (or the folder, if no agent is set). For review's button.</summary>
        internal void LaunchAgent()
        {
            var agent = AgentLauncher.FromSettings();
            if (agent == CodingAgent.None)
            {
                OpenFolder();
                return;
            }
            string? error = AgentLauncher.Launch(agent, session.Root);
            if (error != null) ShowNote($"Couldn't open {AgentLauncher.NameOf(agent)}: {error}");
        }

        private void OpenFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", $"\"{session.Root}\""); }
            catch (Exception ex) { Debug.Log($"CodeAssist: couldn't open the folder: {ex.Message}"); }
        }

        private void ReviewChanges() => OpenReview();

        private void EndSession()
        {
            // A ledger that couldn't be read isn't ended (its file holds a session nobody has seen): the window closes, as
            // closing review does, and the next Start Session reads the file again.
            if (SessionLifecycle.RefuseEnd(session.Ledger) is { } refusal)
            {
                Debug.Log($"CodeAssist: End Session for {session.ProjectName} refused (session.json wasn't read); closing keeps the ledger");
                ShowNote(refusal);
                using var told = new MessageBoxDialog(refusal + "\r\n\r\nClose this session's window now?", "End Code Assist Session", MessageBoxButtons.YesNo, Handle);
                if (told.ShowDialog(this) == DialogResult.Yes) Close();
                return;
            }
            // Unreviewed changes, or only an Applied list that ending clears: ask first. Neither: end as always.
            if (SessionLifecycle.EndConfirmText(changes.Count, session.Ledger.History().Count) is { } question)
            {
                using var confirm = new MessageBoxDialog(question, "End Code Assist Session", MessageBoxButtons.YesNo, Handle);
                if (confirm.ShowDialog(this) != DialogResult.Yes) return;
            }
            // Only an explicit End Session ends the ledger; closing otherwise keeps it for the next Start Session to continue.
            if (SessionLifecycle.End(session.Ledger) == null)
                Debug.Log($"CodeAssist: session for {session.ProjectName} ended by End Session (ledger cleared)");
            Close();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero) WindowHelper.CenterFormOnWindow(this, owner);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(100, 100, 120));
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closing = true;
            base.OnFormClosed(e);
            noteToolTip.Dispose();
            if (review != null && !review.IsDisposed) review.CloseForSessionEnd();
            if (requests != null && !requests.IsDisposed) requests.Close();
            refreshTimer.Stop();
            refreshTimer.Dispose();
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            CodeAssistSession.Unregister(session);
            session.Window = null;
            Debug.Log($"CodeAssist: session for {session.ProjectName} ended");
        }
    }
}
