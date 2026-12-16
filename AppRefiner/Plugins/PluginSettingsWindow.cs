namespace AppRefiner.Plugins
{
    /// <summary>A plugin's settings panel in a window of its own, titled with the plugin's name. One window per plugin.</summary>
    internal sealed class PluginSettingsWindow : Form
    {
        private static readonly Dictionary<string, PluginSettingsWindow> open = new(StringComparer.OrdinalIgnoreCase);

        public static void Show(IAppRefinerPlugin plugin, IWin32Window owner)
        {
            if (open.TryGetValue(plugin.Name, out var existing) && !existing.IsDisposed)
            {
                existing.Activate();
                return;
            }

            Control? panel;
            try { panel = plugin.CreateSettingsPanel(); }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"Plugins: {plugin.Name}'s settings panel failed");
                return;
            }
            if (panel == null) return;

            var window = new PluginSettingsWindow(plugin.Name, panel);
            open[plugin.Name] = window;
            window.FormClosed += (s, e) => open.Remove(plugin.Name);
            // CenterParent only applies to ShowDialog: center on the owner ourselves, kept on its screen
            if (owner is Control parent)
            {
                var bounds = parent.RectangleToScreen(parent.ClientRectangle);
                var area = Screen.FromControl(parent).WorkingArea;
                int x = Math.Clamp(bounds.Left + (bounds.Width - window.Width) / 2, area.Left, Math.Max(area.Left, area.Right - window.Width));
                int y = Math.Clamp(bounds.Top + (bounds.Height - window.Height) / 2, area.Top, Math.Max(area.Top, area.Bottom - window.Height));
                window.StartPosition = FormStartPosition.Manual;
                window.Location = new Point(x, y);
            }
            window.Show(owner);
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
