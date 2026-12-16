namespace AppRefiner.Plugins
{
    /// <summary>A plugin's settings panel in a modal window of its own, titled with the plugin's name.</summary>
    internal sealed class PluginSettingsWindow : Form
    {
        public static void Show(IAppRefinerPlugin plugin, IWin32Window owner)
        {
            Control? panel;
            try { panel = plugin.CreateSettingsPanel(); }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"Plugins: {plugin.Name}'s settings panel failed");
                return;
            }
            if (panel == null) return;

            using var window = new PluginSettingsWindow(plugin.Name, panel);
            window.ShowDialog(owner);
        }

        private PluginSettingsWindow(string name, Control panel)
        {
            Text = $"{name} Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Font;
            Font = new Font("Segoe UI", 9F);

            const int pad = 12;
            panel.Location = new Point(pad, pad);

            var close = new Button
            {
                Text = "Close",
                Size = new Size(75, 23),
                UseVisualStyleBackColor = true
            };
            close.Location = new Point(pad + panel.Width - close.Width, pad + panel.Height + pad);
            close.Click += (s, e) => Close();

            ClientSize = new Size(panel.Width + 2 * pad, close.Bottom + pad);
            Controls.Add(panel);
            Controls.Add(close);
            AcceptButton = close;
            CancelButton = close;
        }
    }
}
