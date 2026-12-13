namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Asks whether to continue the code assist session that's still going or start fresh (spec §7.5), in AppRefiner's
    /// borderless dialog style. Continue this session returns Yes, Start fresh No, Cancel Cancel; Enter continues,
    /// Escape cancels. Own it to App Designer: pass the main handle to the constructor and to ShowDialog.
    /// </summary>
    public class SessionContinueDialog : Form
    {
        private const int MessageWidth = 440;
        private const int Gutter = 20;
        private const int ButtonGap = 8;
        private const int ButtonHeight = 30;

        private readonly Panel headerPanel = new();
        private readonly Label headerLabel = new();
        private readonly Label messageLabel = new();
        private readonly Button continueButton = new();
        private readonly Button freshButton = new();
        private readonly Button cancelButton = new();
        private readonly IntPtr owner;
        private DialogHelper.ModalDialogMouseHandler? mouseHandler;

        public SessionContinueDialog(string title, string message, IntPtr owner = default)
        {
            this.owner = owner;
            InitializeComponent(title, message);
        }

        /// <summary>Shows the dialog owned by <paramref name="mainHandle"/>: true to continue, false to start fresh, null to cancel.</summary>
        public static bool? Ask(string title, string message, IntPtr mainHandle)
        {
            using var dialog = new SessionContinueDialog(title, message, mainHandle);
            return dialog.ShowDialog(new WindowWrapper(mainHandle)) switch
            {
                DialogResult.Yes => true,
                DialogResult.No => false,
                _ => null,
            };
        }

        private void InitializeComponent(string title, string message)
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

            messageLabel.Text = message;
            messageLabel.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            messageLabel.AutoSize = true;
            messageLabel.MaximumSize = new Size(MessageWidth, 0);
            messageLabel.Location = new Point(Gutter, headerPanel.Height + Gutter);

            Setup(continueButton, "Continue this session", DialogResult.Yes, 0);
            Setup(freshButton, "Start fresh", DialogResult.No, 1);
            Setup(cancelButton, "Cancel", DialogResult.Cancel, 2);
            AcceptButton = continueButton;
            CancelButton = cancelButton;

            Controls.Add(headerPanel);
            Controls.Add(messageLabel);
            Controls.AddRange(new Control[] { continueButton, freshButton, cancelButton });

            // Sized from the wrapped message and the buttons' text (measured, so nothing clips at any font).
            int messageHeight = messageLabel.GetPreferredSize(new Size(MessageWidth, 0)).Height;
            int buttonsTop = messageLabel.Top + messageHeight + Gutter;
            var buttons = new[] { continueButton, freshButton, cancelButton };
            int buttonsWidth = buttons.Sum(b => b.Width) + ButtonGap * (buttons.Length - 1);
            int width = Math.Max(MessageWidth + 2 * Gutter, buttonsWidth + 2 * Gutter);
            ClientSize = new Size(width, buttonsTop + ButtonHeight + 14);
            int x = width - Gutter;
            foreach (var b in buttons.Reverse())
            {
                x -= b.Width;
                b.Location = new Point(x, buttonsTop);
                x -= ButtonGap;
            }

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual; // centred on the owner in OnShown
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(240, 240, 245);
            Padding = new Padding(1);
            Text = title;

            ResumeLayout(false);
            PerformLayout();
        }

        private static void Setup(Button button, string text, DialogResult result, int tabIndex)
        {
            button.Text = text;
            button.DialogResult = result;
            button.TabIndex = tabIndex;
            button.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            int textWidth = TextRenderer.MeasureText(text, button.Font).Width;
            button.Size = new Size(Math.Max(100, textWidth + 28), ButtonHeight);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero)
            {
                WindowHelper.CenterFormOnWindow(this, owner);
                if (Modal) mouseHandler = new DialogHelper.ModalDialogMouseHandler(this, headerPanel, owner);
            }
            else CenterToScreen();
            continueButton.Focus();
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
