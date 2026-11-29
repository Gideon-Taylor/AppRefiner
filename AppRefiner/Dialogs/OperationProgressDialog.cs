using AppRefiner.ProjectSync;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Runs a long operation off the dialog's thread while showing its phase, a progress bar (or a
    /// running count when the total isn't known) and the current item, with a Cancel button that
    /// signals <see cref="Token"/>. Closes itself when the operation finishes; ShowDialog returns
    /// OK when it completed, Cancel when it was cancelled, Abort when it threw (see <see cref="Error"/>).
    /// </summary>
    public class OperationProgressDialog : Form
    {
        private readonly IntPtr owner;
        private readonly Func<OperationProgressDialog, Task> work;
        private readonly CancellationTokenSource cancellation = new();
        private readonly Panel headerPanel = new();
        private readonly Label phaseLabel = new();
        private readonly ProgressBar bar = new();
        private readonly Label currentLabel = new();
        private readonly Button cancelButton = new();
        private readonly System.Windows.Forms.Timer refresh = new() { Interval = 100 };
        private DialogHelper.ModalDialogMouseHandler? mouseHandler;
        private volatile object? latest;       // boxed SyncProgress: written by the operation, shown by the timer
        private string? shownPhase;
        private bool finished;

        /// <param name="work">The operation; report through <see cref="Progress"/> and honour <see cref="Token"/>.</param>
        public OperationProgressDialog(string title, Func<OperationProgressDialog, Task> work, IntPtr owner)
        {
            this.owner = owner;
            this.work = work;
            Progress = new Reporter(this);
            InitializeComponent(title);
        }

        public CancellationToken Token => cancellation.Token;

        public IProgress<SyncProgress> Progress { get; }

        /// <summary>What the operation threw (other than a cancellation), if anything.</summary>
        public Exception? Error { get; private set; }

        private sealed class Reporter : IProgress<SyncProgress>
        {
            private readonly OperationProgressDialog dialog;
            public Reporter(OperationProgressDialog dialog) => this.dialog = dialog;
            public void Report(SyncProgress value) => dialog.latest = value;
        }

        private void InitializeComponent(string title)
        {
            SuspendLayout();
            const int width = 560;

            headerPanel.BackColor = Color.FromArgb(50, 50, 60);
            headerPanel.Dock = DockStyle.Top;
            headerPanel.Height = 30;
            headerPanel.Controls.Add(new Label
            {
                Text = title,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
            });

            phaseLabel.Location = new Point(20, 44);
            phaseLabel.Size = new Size(width - 40, 20);
            phaseLabel.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold, GraphicsUnit.Point);
            phaseLabel.Text = "Starting...";

            bar.Location = new Point(20, 68);
            bar.Size = new Size(width - 40, 20);
            bar.Style = ProgressBarStyle.Marquee;

            currentLabel.Location = new Point(20, 94);
            currentLabel.Size = new Size(width - 40, 34);
            currentLabel.Font = new Font("Segoe UI", 8.5F, FontStyle.Regular, GraphicsUnit.Point);
            currentLabel.ForeColor = SystemColors.GrayText;
            currentLabel.AutoEllipsis = true;

            cancelButton.Text = "Cancel";
            cancelButton.Size = new Size(100, 30);
            cancelButton.Location = new Point(width - 20 - 100, 136);
            cancelButton.BackColor = Color.FromArgb(100, 100, 100);
            cancelButton.ForeColor = Color.White;
            cancelButton.FlatStyle = FlatStyle.Flat;
            cancelButton.FlatAppearance.BorderSize = 0;
            cancelButton.Click += (s, e) => RequestCancel();

            refresh.Tick += (s, e) => ShowLatest();

            Text = title;
            ClientSize = new Size(width, 180);
            Controls.Add(headerPanel);
            Controls.Add(phaseLabel);
            Controls.Add(bar);
            Controls.Add(currentLabel);
            Controls.Add(cancelButton);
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

        private void RequestCancel()
        {
            if (cancellation.IsCancellationRequested) return;
            cancellation.Cancel();
            cancelButton.Enabled = false;
            cancelButton.Text = "Cancelling...";
        }

        private void ShowLatest()
        {
            if (latest is not SyncProgress p) return;
            if (p.Phase != shownPhase)
            {
                shownPhase = p.Phase;
                bar.Style = p.Total > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            }
            if (p.Total > 0)
            {
                bar.Maximum = p.Total;
                bar.Value = Math.Clamp(p.Done, 0, p.Total);
                phaseLabel.Text = $"{p.Phase}: {p.Done:N0} of {p.Total:N0}";
            }
            else
            {
                phaseLabel.Text = $"{p.Phase}: {p.Done:N0}";
            }
            currentLabel.Text = p.Current;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero) WindowHelper.CenterFormOnWindow(this, owner);
            if (Modal && owner != IntPtr.Zero)
                mouseHandler = new DialogHelper.ModalDialogMouseHandler(this, headerPanel, owner);
            refresh.Start();

            Task.Run(() => work(this)).ContinueWith(t =>
            {
                DialogResult result;
                if (t.IsCanceled || t.Exception?.InnerException is OperationCanceledException) result = DialogResult.Cancel;
                else if (t.Exception != null) { Error = t.Exception.InnerException ?? t.Exception; result = DialogResult.Abort; }
                else result = cancellation.IsCancellationRequested ? DialogResult.Cancel : DialogResult.OK;
                try
                {
                    BeginInvoke(() =>
                    {
                        finished = true;
                        DialogResult = result;
                        Close();
                    });
                }
                catch (InvalidOperationException)
                {
                    // Handle already gone.
                }
            });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Only the operation finishing closes the dialog; closing early just asks it to stop.
            if (!finished)
            {
                e.Cancel = true;
                RequestCancel();
                return;
            }
            base.OnFormClosing(e);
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
                RequestCancel();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            refresh.Stop();
            refresh.Dispose();
            mouseHandler?.Dispose();
            mouseHandler = null;
            cancellation.Dispose();
        }
    }
}
