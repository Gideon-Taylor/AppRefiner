namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Borderless single-line text prompt in AppRefiner's dialog style.
    /// Enter accepts, Escape cancels.
    /// </summary>
    public class TextPromptDialog : Form
    {
        private readonly Panel headerPanel = new();
        private readonly Label headerLabel = new();
        private readonly Label promptLabel = new();
        private readonly TextBox inputTextBox = new();
        private readonly Button okButton = new();
        private readonly Button cancelButton = new();
        private readonly IntPtr owner;
        private DialogHelper.ModalDialogMouseHandler? mouseHandler;

        /// <summary>The entered text (trimmed) after the dialog returns OK.</summary>
        public string Value { get; private set; } = string.Empty;

        public TextPromptDialog(string title, string prompt, string initialValue = "", IntPtr owner = default)
        {
            this.owner = owner;
            InitializeComponent(title, prompt, initialValue);
        }

        private void InitializeComponent(string title, string prompt, string initialValue)
        {
            SuspendLayout();

            headerPanel.BackColor = Color.FromArgb(50, 50, 60);
            headerPanel.Dock = DockStyle.Top;
            headerPanel.Height = 30;
            headerPanel.Controls.Add(headerLabel);

            headerLabel.Text = title;
            headerLabel.ForeColor = Color.White;
            headerLabel.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            headerLabel.Dock = DockStyle.Fill;
            headerLabel.TextAlign = ContentAlignment.MiddleCenter;

            promptLabel.Text = prompt;
            promptLabel.Location = new Point(12, 40);
            promptLabel.Size = new Size(576, 34);
            promptLabel.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

            inputTextBox.BorderStyle = BorderStyle.FixedSingle;
            inputTextBox.Location = new Point(12, 78);
            inputTextBox.Size = new Size(576, 25);
            inputTextBox.Font = new Font("Consolas", 10F, FontStyle.Regular, GraphicsUnit.Point);
            inputTextBox.Text = initialValue;
            inputTextBox.TabIndex = 0;

            okButton.Text = "&OK";
            okButton.Location = new Point(432, 114);
            okButton.Size = new Size(75, 28);
            okButton.TabIndex = 1;
            okButton.Click += (_, _) =>
            {
                Value = inputTextBox.Text.Trim();
                DialogResult = DialogResult.OK;
                Close();
            };

            cancelButton.Text = "&Cancel";
            cancelButton.Location = new Point(513, 114);
            cancelButton.Size = new Size(75, 28);
            cancelButton.TabIndex = 2;
            cancelButton.DialogResult = DialogResult.Cancel;

            AcceptButton = okButton;
            CancelButton = cancelButton;
            ClientSize = new Size(600, 154);
            Controls.Add(headerPanel);
            Controls.Add(promptLabel);
            Controls.Add(inputTextBox);
            Controls.Add(okButton);
            Controls.Add(cancelButton);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(240, 240, 245);
            Padding = new Padding(1);
            Text = title;

            ResumeLayout(false);
            PerformLayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            if (owner != IntPtr.Zero)
            {
                WindowHelper.CenterFormOnWindow(this, owner);
            }
            if (Modal && owner != IntPtr.Zero)
            {
                mouseHandler = new DialogHelper.ModalDialogMouseHandler(this, headerPanel, owner);
            }

            inputTextBox.Focus();
            inputTextBox.SelectAll();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(100, 100, 120));
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            mouseHandler?.Dispose();
            mouseHandler = null;
        }
    }
}
