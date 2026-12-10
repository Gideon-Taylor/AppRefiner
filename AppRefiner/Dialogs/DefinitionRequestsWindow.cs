using AppRefiner.CodeAssist;
using System.Text;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// The agent's open definition requests (request_definition_work): App Designer work it can't do
    /// itself, as ordered steps. The developer does the work in App Designer and answers Done (checked
    /// against the database and re-synced), Later (stays listed here) or Decline. A field change
    /// (request_field_change) has Apply instead of Done: AppRefiner makes it through %Metadata, then
    /// checks and re-syncs as Done does. Non-modal, owned by App Designer, on AppRefiner's UI thread.
    /// </summary>
    public class DefinitionRequestsWindow : Form
    {
        private readonly CodeAssistSession session;
        private readonly IntPtr owner;
        private readonly ListBox requestList = new();
        private readonly TextBox details = new();
        private readonly Label statusLabel = new();
        private readonly Button doneButton = new();
        private readonly Button laterButton = new();
        private readonly Button declineButton = new();
        private readonly Button closeButton = new();
        private readonly ToolTip toolTip = new();
        private List<Ticket> requests = new();
        private bool busy;

        public DefinitionRequestsWindow(CodeAssistSession session, IntPtr owner)
        {
            this.session = session;
            this.owner = owner;
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            SuspendLayout();
            const int width = 640;

            var headerPanel = new Panel { BackColor = Color.FromArgb(50, 50, 60), Dock = DockStyle.Top, Height = 30 };
            var headerLabel = new Label
            {
                Text = $"Definition Requests: {session.ProjectName}",
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            headerPanel.Controls.Add(headerLabel);
            headerPanel.MouseDown += DragByHeader;
            headerLabel.MouseDown += DragByHeader;

            var caption = new Label
            {
                Text = "App Designer work the agent needs: do it and save, then click Done. Field changes: check them, then Apply.",
                Location = new Point(20, 40),
                Size = new Size(width - 40, 18),
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
            };

            requestList.Location = new Point(20, 62);
            requestList.Size = new Size(width - 40, 92);
            requestList.IntegralHeight = false;
            requestList.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            requestList.SelectedIndexChanged += (s, e) => ShowSelected();

            details.Location = new Point(20, 162);
            details.Size = new Size(width - 40, 300);
            details.Multiline = true;
            details.ReadOnly = true;
            details.ScrollBars = ScrollBars.Vertical;
            details.BackColor = Color.White;
            details.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point);

            statusLabel.Location = new Point(20, 468);
            statusLabel.Size = new Size(width - 40, 36);
            statusLabel.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

            Style(doneButton, "Done", new Point(20, 510), 110, Color.FromArgb(0, 120, 215));
            Style(laterButton, "Later", new Point(138, 510), 100, Color.FromArgb(100, 100, 100));
            Style(declineButton, "Decline...", new Point(246, 510), 110, Color.FromArgb(100, 100, 100));
            Style(closeButton, "Close", new Point(width - 20 - 90, 510), 90, Color.FromArgb(100, 100, 100));
            doneButton.Click += async (s, e) => await DoneAsync();
            laterButton.Click += (s, e) => Answer(RequestAnswer.Deferred, null);
            declineButton.Click += (s, e) => Decline();
            closeButton.Click += (s, e) => Close();

            toolTip.SetToolTip(doneButton, "The work is done and saved: AppRefiner checks the database and re-syncs what changed for the agent");
            toolTip.SetToolTip(laterButton, "Not now: the request stays open here, and the agent is told it's deferred");
            toolTip.SetToolTip(declineButton, "This won't be done: tell the agent why");
            toolTip.SetToolTip(closeButton, "Close this window; open requests stay open (the session window shows them)");

            Text = $"Definition Requests: {session.ProjectName}";
            ClientSize = new Size(width, 556);
            Controls.AddRange(new Control[] { headerPanel, caption, requestList, details, statusLabel, doneButton, laterButton, declineButton, closeButton });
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

        /// <summary>Re-reads the open requests, selecting <paramref name="select"/> (or keeping the selection).</summary>
        public void Reload(int? select = null)
        {
            if (IsDisposed) return;
            int? keep = select ?? Selected?.Id;
            requests = session.Tickets.OpenRequests();
            requestList.BeginUpdate();
            requestList.Items.Clear();
            foreach (var ticket in requests)
            {
                string state = ticket.Request!.Answer == RequestAnswer.Deferred ? "later" : "waiting";
                if (ticket.Request.FieldChange is { } field) state = field.AppliedUtc != null ? "applied, not re-synced" : $"field change, {state}";
                requestList.Items.Add($"#{ticket.Id}  {ticket.Summary}  ({state})");
            }
            requestList.EndUpdate();
            int index = keep == null ? -1 : requests.FindIndex(t => t.Id == keep);
            if (index < 0 && requests.Count > 0) index = 0;
            requestList.SelectedIndex = index;
            ShowSelected();
        }

        private Ticket? Selected => requestList.SelectedIndex >= 0 && requestList.SelectedIndex < requests.Count
            ? requests[requestList.SelectedIndex] : null;

        private void ShowSelected()
        {
            var ticket = Selected;
            if (ticket?.Request is not { } request)
            {
                details.Text = requests.Count == 0 ? "No open requests from the agent." : string.Empty;
                UpdateButtons();
                return;
            }

            var text = new StringBuilder();
            text.AppendLine($"#{ticket.Id}  {ticket.Summary}");
            text.AppendLine($"Asked {ticket.SubmittedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" +
                            (request.Answer == RequestAnswer.Deferred ? ", put off until later" : ""));
            text.AppendLine();
            text.AppendLine("Why:");
            text.AppendLine(request.Reason);
            text.AppendLine();
            if (request.FieldChange is { } field)
            {
                text.AppendLine(field.AppliedUtc == null
                    ? "Apply has AppRefiner make this change in the database (through %Metadata in App Designer, saved only if every step works):"
                    : $"Applied {field.AppliedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}; Done re-checks and re-syncs it:");
                foreach (string step in request.Steps) text.AppendLine($"  - {step}");
                if (field.ApplyLog != null)
                {
                    text.AppendLine();
                    text.AppendLine("Last apply:");
                    foreach (string line in field.ApplyLog.Split('\n')) text.AppendLine($"  {line}");
                }
            }
            else
            {
                text.AppendLine("Steps in App Designer:");
                for (int i = 0; i < request.Steps.Count; i++)
                    text.AppendLine($"  {i + 1}. {request.Steps[i]}");
            }
            if (request.FieldChange == null && request.Verify.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("On Done, AppRefiner checks these are in the database and re-syncs them:");
                foreach (string v in request.Verify) text.AppendLine($"  {v}");
            }
            if (request.DependentFiles.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("The agent's files that need this:");
                foreach (string f in request.DependentFiles) text.AppendLine($"  {f}");
            }
            if (!request.CanDefer)
            {
                text.AppendLine();
                text.AppendLine("The agent can't carry on without this, so Later isn't offered.");
            }
            details.Text = text.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
            details.SelectionStart = 0;
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            var request = Selected?.Request;
            bool apply = request?.FieldChange is { AppliedUtc: null };
            doneButton.Text = apply ? "Apply" : "Done";
            toolTip.SetToolTip(doneButton, apply
                ? "AppRefiner makes this field change in the database (all of it or none), then re-syncs the field for the agent"
                : "The work is done and saved: AppRefiner checks the database and re-syncs what changed for the agent");
            doneButton.Enabled = !busy && request != null;
            declineButton.Enabled = !busy && request != null;
            laterButton.Enabled = !busy && request != null && request.CanDefer && request.Answer != RequestAnswer.Deferred;
        }

        private async Task DoneAsync()
        {
            var ticket = Selected;
            if (ticket == null || busy) return;
            busy = true;
            UpdateButtons();
            bool fieldChange = ticket.Request?.FieldChange != null;
            statusLabel.Text = fieldChange && ticket.Request!.FieldChange!.AppliedUtc == null
                ? "Applying the field change in App Designer..."
                : "Checking the database and re-syncing...";
            RequestDoneResult result;
            try
            {
                result = await Task.Run(() => fieldChange ? FieldChanges.ApplyAsync(session, ticket) : DefinitionRequests.DoneAsync(session, ticket));
            }
            catch (Exception ex)
            {
                result = new RequestDoneResult(false, $"Couldn't check: {ex.Message}");
            }
            if (IsDisposed) return;
            busy = false;
            statusLabel.Text = result.Message;
            Reload();
        }

        private void Decline()
        {
            var ticket = Selected;
            if (ticket == null || busy) return;
            using var prompt = new TextPromptDialog("Decline Request",
                $"Decline #{ticket.Id} ({ticket.Summary})? Why? (optional, the agent reads it)", "", Handle);
            if (prompt.ShowDialog(this) != DialogResult.OK) return;
            Answer(RequestAnswer.Declined, string.IsNullOrWhiteSpace(prompt.Value) ? "declined (no reason given)" : prompt.Value);
        }

        private void Answer(RequestAnswer answer, string? detail)
        {
            var ticket = Selected;
            if (ticket == null || busy) return;
            if (!session.Tickets.Answer(ticket.Id, answer, detail ?? (answer == RequestAnswer.Deferred ? "the developer will do it later" : null)))
                statusLabel.Text = $"#{ticket.Id} isn't open any more.";
            else
                statusLabel.Text = answer == RequestAnswer.Deferred ? $"#{ticket.Id} put off: it stays listed here." : $"Declined #{ticket.Id}.";
            Reload();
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
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(100, 100, 120));
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }
}
