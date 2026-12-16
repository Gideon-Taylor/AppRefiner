namespace AppRefiner.Plugins
{
    public partial class PluginManagerDialog : Form
    {
        private readonly string _pluginDirectory;

        // Public property to access the plugin directory
        public string PluginDirectory => txtPluginDirectory.Text;

        /// <summary>
        /// True if LoadPlugins was called during this dialog session (i.e. Refresh was clicked).
        /// Used by MainForm to know whether managers need reinitialization regardless of dialog result.
        /// </summary>
        public bool PluginsRefreshed { get; private set; }

        private readonly PluginHost? _pluginHost;
        private readonly Button btnConfigure;

        public PluginManagerDialog(string pluginDirectory, PluginHost? pluginHost = null)
        {
            InitializeComponent();
            _pluginDirectory = pluginDirectory;
            _pluginHost = pluginHost;

            // Configure...: the selected plugin's settings, in a window of their own
            btnConfigure = new Button
            {
                Text = "Configure...",
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                Location = new Point(btnSave.Left - 91, btnSave.Top),
                Size = new Size(85, btnSave.Height),
                Enabled = false,
                UseVisualStyleBackColor = true
            };
            btnConfigure.Click += (s, e) => ConfigureSelected();
            Controls.Add(btnConfigure);
            lstPlugins.SelectedIndexChanged += (s, e) => btnConfigure.Enabled = SelectedConfigurable().Any();
            lstPlugins.DoubleClick += (s, e) => ConfigureSelected();
        }

        /// <summary>The plugins in the selected row's DLL that have settings.</summary>
        private IEnumerable<IAppRefinerPlugin> SelectedConfigurable()
        {
            if (_pluginHost == null || lstPlugins.SelectedItems.Count == 0) return [];
            if (lstPlugins.SelectedItems[0].Tag is not PluginMetadata meta) return [];
            return _pluginHost.Plugins.Where(p =>
                string.Equals(p.GetType().Assembly.GetName().Name, meta.AssemblyName, StringComparison.OrdinalIgnoreCase)
                && p.HasSettings);
        }

        private void ConfigureSelected()
        {
            foreach (var plugin in SelectedConfigurable())
                PluginSettingsWindow.Show(plugin, this);
        }

        private void PluginManagerDialog_Load(object sender, EventArgs e)
        {
            txtPluginDirectory.Text = _pluginDirectory;
            RefreshPluginList();
        }

        private void RefreshPluginList()
        {
            lstPlugins.Items.Clear();

            var plugins = PluginManager.GetLoadedPluginMetadata();
            foreach (var plugin in plugins)
            {
                var item = new ListViewItem(plugin.AssemblyName);
                item.SubItems.Add(plugin.Version);
                item.SubItems.Add(plugin.LinterCount.ToString());
                item.SubItems.Add(plugin.StylerCount.ToString());
                item.SubItems.Add(plugin.CommandCount.ToString());
                item.SubItems.Add(plugin.RefactorCount.ToString());
                item.SubItems.Add(plugin.LanguageExtensionCount.ToString());
                item.SubItems.Add(plugin.FilePath.Replace($@"{_pluginDirectory}\",""));
                item.Tag = plugin;
                if (_pluginHost != null && _pluginHost.Plugins.Any(p => p.HasSettings &&
                        string.Equals(p.GetType().Assembly.GetName().Name, plugin.AssemblyName, StringComparison.OrdinalIgnoreCase)))
                    item.ToolTipText = "Has settings: double-click or Configure...";

                lstPlugins.Items.Add(item);
            }

            // Update status
            lblStatus.Text = $"Loaded {plugins.Count} plugins with " +
                             $"{plugins.Sum(p => p.LinterCount)} linters, " +
                             $"{plugins.Sum(p => p.StylerCount)} stylers, " +
                             $"{plugins.Sum(p => p.CommandCount)} commands, " +
                             $"{plugins.Sum(p => p.RefactorCount)} refactors, and " +
                             $"{plugins.Sum(p => p.LanguageExtensionCount)} extensions";
        }

        private void btnBrowse_Click(object sender, EventArgs e)
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Select Plugin Directory",
                UseDescriptionForTitle = true,
                SelectedPath = txtPluginDirectory.Text
            };

            if (dialog.ShowDialog() == DialogResult.OK)
            {
                txtPluginDirectory.Text = dialog.SelectedPath;
            }
        }

        private void btnSave_Click(object sender, EventArgs e)
        {
            Properties.Settings.Default.PluginDirectory = txtPluginDirectory.Text;
            Properties.Settings.Default.Save();

            DialogResult = DialogResult.OK;
            Close();
        }

        private void btnCancel_Click(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void btnRefresh_Click(object sender, EventArgs e)
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                int count = PluginManager.LoadPlugins(txtPluginDirectory.Text);
                PluginsRefreshed = true;
                _pluginHost?.Load();
                RefreshPluginList();
                MessageBox.Show($"Successfully loaded {count} plugin assemblies.",
                    "Plugins Loaded", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading plugins: {ex.Message}",
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }
    }
}
