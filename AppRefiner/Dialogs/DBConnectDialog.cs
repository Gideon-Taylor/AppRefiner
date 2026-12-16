using AppRefiner.Database;
using AppRefiner.Database.SqlProxy;
using AppRefiner.Properties;
using System.DirectoryServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PeopleCodeParser.SelfHosted;

namespace AppRefiner.Dialogs
{
    /// <summary>
    /// Dialog for connecting to a database
    /// </summary>
    public class DBConnectDialog : Form, IMessageFilter
    {
        // Data manager that will be created when connection is successful
        public IDataManager? DataManager { get; private set; }

        /// <summary>
        /// Human-readable description of the successful connection (e.g. "Bootstrap as SYSADM"
        /// or "Read-only as PSRO"), set on DialogResult.OK. Null until a connection succeeds.
        /// </summary>
        public string? ConnectionDescription { get; private set; }

        /// <summary>
        /// PeopleTools version string stamped from GetToolsVersion() on successful connect.
        /// </summary>
        public string? ToolsVersion { get; private set; }

        /// <summary>
        /// Key the successful connection's settings are saved under (the DB name, or the DB
        /// service for LDAP), set on DialogResult.OK. Used to forget them later.
        /// </summary>
        public string? SettingsKey { get; private set; }

        // Class to store database connection settings
        /// <summary>Combo entry for connecting through App Designer's own SAM session.</summary>
        private const string SamProxyType = "App Designer Proxy";
        private const string OracleType = "Oracle";
        private const string SqlServerType = "SQL Server";

        private class DbConnectionSettings
        {
            /// <summary>
            /// Connection type this database was last connected with. Empty for settings saved
            /// before the type was persisted — those fall back to TNS/DSN list inference in
            /// <see cref="SelectDatabaseByName"/>. Required for <see cref="SamProxyType"/>,
            /// whose DB name appears in neither list.
            /// </summary>
            public string DbType { get; set; } = string.Empty;
            public bool IsReadOnly { get; set; }
            public bool IsLdap { get; set; }
            public string LdapServer { get; set; } = string.Empty;
            public string Context { get; set; } = string.Empty;
            public string DbService { get; set; } = string.Empty;
            public string LdapDescriptor { get; set; } = string.Empty;
            public string Username { get; set; } = string.Empty;
            public string Namespace { get; set; } = string.Empty;
            public string? EncryptedPassword { get; set; }

            public DbConnectionSettings() { }

            public DbConnectionSettings(string dbType, bool isReadOnly, bool isLdap, string ldapServer, string context, string dbService, string ldapDescriptor, string username, string @namespace, string? encryptedPassword = null)
            {
                DbType = dbType;
                IsReadOnly = isReadOnly;
                IsLdap = isLdap;
                LdapServer = ldapServer;
                Context = context;
                DbService = dbService;
                LdapDescriptor = ldapDescriptor;
                Username = username;
                Namespace = @namespace;
                EncryptedPassword = encryptedPassword;
            }
        }

        // Dictionary to store connection settings for each database
        private static Dictionary<string, DbConnectionSettings>? savedSettings;

        // Track if settings were loaded successfully
        private bool settingsLoaded = false;

        // Cached database connection lists for smart detection
        private List<string> oracleNames = new();
        private List<string> sqlServerDsns = new();
        private readonly Dictionary<string, string> ldapServiceDescriptors = new(StringComparer.OrdinalIgnoreCase);
        // Descriptors for aliases that came from a tnsnames.ora IFILE include — the
        // managed ODP.NET driver cannot resolve those aliases itself, so we connect
        // with the full descriptor instead (mirrors ldapServiceDescriptors)
        private readonly Dictionary<string, string> tnsServiceDescriptors = new(StringComparer.OrdinalIgnoreCase);
        private int tnsFailedIncludeCount;

        // UI Controls
        // UI Controls
        private readonly Panel headerPanel;
        private readonly Label headerLabel;
        private readonly Label dbTypeLabel;
        private readonly ComboBox dbTypeComboBox;
        private readonly Label dbNameLabel;
        private readonly ComboBox dbNameComboBox;
        private readonly Label dbNameHintLabel;
        private readonly RadioButton bootstrapRadioButton;
        private readonly RadioButton readOnlyRadioButton;
        private readonly Label connectionTypeLabel;
        private readonly ComboBox connectionTypeComboBox;
        private readonly Label ldapServerLabel;
        private readonly TextBox ldapServerTextBox;
        private readonly Label contextLabel;
        private readonly TextBox contextTextBox;
        private readonly Label dbServiceLabel;
        private readonly ComboBox dbServiceComboBox;
        private readonly Button loadButton;
        private readonly Label namespaceLabel;
        private readonly TextBox namespaceTextBox;
        private readonly Label usernameLabel;
        private readonly TextBox usernameTextBox;
        private readonly Label passwordLabel;
        private readonly TextBox passwordTextBox;
        private readonly CheckBox savePasswordCheckBox;
        private readonly Button connectButton;
        private readonly Button cancelButton;
        private readonly IntPtr owner;
        private DialogHelper.ModalDialogMouseHandler? mouseHandler;
        private readonly Label loadingLabel;
        private readonly ProgressBar loadingProgressBar;
        private bool isConnecting = false;
        private bool isInitialLoad = true;
        // Auto-connect waits out a short countdown that any click or key press in the dialog
        // cancels, so saved settings (e.g. Save Password) can be changed before it connects.
        private const int AutoConnectDelaySeconds = 3;
        private System.Windows.Forms.Timer? autoConnectTimer;
        private int autoConnectSecondsLeft;
        private bool isLoadingConnections;
        // Default DB selection is deferred until the async connection-list load completes
        private readonly string? pendingDefaultDbName;
        // App Designer process backing the SAM proxy option; null hides that option entirely
        private readonly AppDesignerProcess? appDesignerProcess;

        /// <summary>
        /// Initializes a new instance of the DBConnectDialog class
        /// </summary>
        /// <param name="owner">The owner window handle</param>
        /// <param name="defaultDbName">Optional default database name to select</param>
        /// <param name="process">
        /// App Designer process whose signed-on SAM session backs the "App Designer Proxy"
        /// connection type. When null that option is not offered.
        /// </param>
        public DBConnectDialog(IntPtr owner = default, string? defaultDbName = null, AppDesignerProcess? process = null)
        {
            this.headerPanel = new Panel();
            this.headerLabel = new Label();
            this.dbTypeLabel = new Label();
            this.dbTypeComboBox = new ComboBox();
            this.dbNameLabel = new Label();
            this.dbNameComboBox = new ComboBox();
            this.dbNameHintLabel = new Label();
            this.bootstrapRadioButton = new RadioButton();
            this.readOnlyRadioButton = new RadioButton();
            this.connectionTypeLabel = new Label();
            this.connectionTypeComboBox = new ComboBox();
            this.ldapServerLabel = new Label();
            this.ldapServerTextBox = new TextBox();
            this.contextLabel = new Label();
            this.contextTextBox = new TextBox();
            this.dbServiceLabel = new Label();
            this.dbServiceComboBox = new ComboBox();
            this.loadButton = new Button();
            this.namespaceLabel = new Label();
            this.namespaceTextBox = new TextBox();
            this.usernameLabel = new Label();
            this.usernameTextBox = new TextBox();
            this.passwordLabel = new Label();
            this.passwordTextBox = new TextBox();
            this.savePasswordCheckBox = new CheckBox();
            this.connectButton = new Button();
            this.cancelButton = new Button();
            this.loadingLabel = new Label();
            this.loadingProgressBar = new ProgressBar();
            this.owner = owner;
            // Must precede InitializeComponent — it decides whether the SAM option is offered
            this.appDesignerProcess = process;

            // Load saved settings
            LoadAllSettings();

            InitializeComponent();

            // Default DB selection happens after the async connection load completes
            pendingDefaultDbName = defaultDbName;
        }

        private void InitializeComponent()
        {
            this.headerPanel.SuspendLayout();
            this.SuspendLayout();

            // headerPanel
            this.headerPanel.BackColor = Color.FromArgb(50, 50, 60);
            this.headerPanel.Dock = DockStyle.Top;
            this.headerPanel.Height = 30;
            this.headerPanel.TabIndex = 0;
            this.headerPanel.Controls.Add(this.headerLabel);

            // headerLabel
            this.headerLabel.Text = "Database Connection";
            this.headerLabel.ForeColor = Color.White;
            this.headerLabel.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            this.headerLabel.Dock = DockStyle.Fill;
            this.headerLabel.TabIndex = 0;
            this.headerLabel.TextAlign = ContentAlignment.MiddleCenter;

            // dbTypeLabel
            this.dbTypeLabel.Text = "Database Type:";
            this.dbTypeLabel.Location = new Point(20, 50);
            this.dbTypeLabel.Size = new Size(100, 23);
            this.dbTypeLabel.TabIndex = 1;
            this.dbTypeLabel.TextAlign = ContentAlignment.MiddleLeft;

            // dbTypeComboBox
            this.dbTypeComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            this.dbTypeComboBox.Location = new Point(130, 50);
            this.dbTypeComboBox.Size = new Size(250, 23);
            this.dbTypeComboBox.TabIndex = 2;
            this.dbTypeComboBox.Items.Add(OracleType);
            this.dbTypeComboBox.Items.Add(SqlServerType);
            // Only offered when we have an App Designer process to broker SAM calls through
            if (this.appDesignerProcess != null)
            {
                this.dbTypeComboBox.Items.Add(SamProxyType);
            }
            this.dbTypeComboBox.SelectedIndex = 0;
            this.dbTypeComboBox.SelectedIndexChanged += DbTypeComboBox_SelectedIndexChanged;

            // dbNameLabel
            this.dbNameLabel.Text = "Database Name:";
            this.dbNameLabel.Location = new Point(20, 80);
            this.dbNameLabel.Size = new Size(100, 23);
            this.dbNameLabel.TabIndex = 3;
            this.dbNameLabel.TextAlign = ContentAlignment.MiddleLeft;

            // dbNameComboBox
            this.dbNameComboBox.DropDownStyle = ComboBoxStyle.DropDown;
            this.dbNameComboBox.Location = new Point(130, 80);
            this.dbNameComboBox.Size = new Size(250, 23);
            this.dbNameComboBox.TabIndex = 4;
            this.dbNameComboBox.SelectedIndexChanged += DbNameComboBox_SelectedIndexChanged;

            // dbNameHintLabel
            this.dbNameHintLabel.Text = string.Empty;
            this.dbNameHintLabel.Location = new Point(130, 105);
            this.dbNameHintLabel.Size = new Size(260, 30);
            this.dbNameHintLabel.TabIndex = 5;
            this.dbNameHintLabel.ForeColor = Color.Gray;
            this.dbNameHintLabel.Font = new Font("Segoe UI", 8F, FontStyle.Italic, GraphicsUnit.Point);
            this.dbNameHintLabel.Visible = false;

            // bootstrapRadioButton
            this.bootstrapRadioButton.Text = "Bootstrap";
            this.bootstrapRadioButton.Location = new Point(138, 128);
            this.bootstrapRadioButton.Size = new Size(86, 23);
            this.bootstrapRadioButton.TabIndex = 6;
            this.bootstrapRadioButton.Checked = true;
            this.bootstrapRadioButton.CheckedChanged += ConnectionTypeRadioButton_CheckedChanged;

            // readOnlyRadioButton
            this.readOnlyRadioButton.Text = "Read Only";
            this.readOnlyRadioButton.Location = new Point(228, 128);
            this.readOnlyRadioButton.Size = new Size(92, 23);
            this.readOnlyRadioButton.TabIndex = 7;
            this.readOnlyRadioButton.CheckedChanged += ConnectionTypeRadioButton_CheckedChanged;

            // connectionTypeLabel
            this.connectionTypeLabel.Text = "Connection Type:";
            this.connectionTypeLabel.Location = new Point(20, 160);
            this.connectionTypeLabel.Size = new Size(100, 23);
            this.connectionTypeLabel.TabIndex = 8;
            this.connectionTypeLabel.TextAlign = ContentAlignment.MiddleLeft;

            // connectionTypeComboBox
            this.connectionTypeComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            this.connectionTypeComboBox.Location = new Point(130, 160);
            this.connectionTypeComboBox.Size = new Size(250, 23);
            this.connectionTypeComboBox.TabIndex = 9;
            this.connectionTypeComboBox.Items.Add("Standard");
            this.connectionTypeComboBox.Items.Add("LDAP");
            this.connectionTypeComboBox.SelectedIndex = 0;
            this.connectionTypeComboBox.SelectedIndexChanged += ConnectionTypeComboBox_SelectedIndexChanged;

            // ldapServerLabel
            this.ldapServerLabel.Text = "LDAP Server:";
            this.ldapServerLabel.Location = new Point(20, 190);
            this.ldapServerLabel.Size = new Size(100, 23);
            this.ldapServerLabel.TabIndex = 10;
            this.ldapServerLabel.TextAlign = ContentAlignment.MiddleLeft;
            this.ldapServerLabel.Visible = false;

            // ldapServerTextBox
            this.ldapServerTextBox.Location = new Point(130, 190);
            this.ldapServerTextBox.Size = new Size(250, 23);
            this.ldapServerTextBox.TabIndex = 11;
            this.ldapServerTextBox.Visible = false;

            // contextLabel
            this.contextLabel.Text = "Context:";
            this.contextLabel.Location = new Point(20, 220);
            this.contextLabel.Size = new Size(100, 23);
            this.contextLabel.TabIndex = 12;
            this.contextLabel.TextAlign = ContentAlignment.MiddleLeft;
            this.contextLabel.Visible = false;

            // contextTextBox
            this.contextTextBox.Location = new Point(130, 220);
            this.contextTextBox.Size = new Size(250, 23);
            this.contextTextBox.TabIndex = 13;
            this.contextTextBox.Visible = false;

            // dbServiceLabel
            this.dbServiceLabel.Text = "DB Service:";
            this.dbServiceLabel.Location = new Point(20, 250);
            this.dbServiceLabel.Size = new Size(100, 23);
            this.dbServiceLabel.TabIndex = 14;
            this.dbServiceLabel.TextAlign = ContentAlignment.MiddleLeft;
            this.dbServiceLabel.Visible = false;

            // dbServiceComboBox
            this.dbServiceComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            this.dbServiceComboBox.Location = new Point(130, 250);
            this.dbServiceComboBox.Size = new Size(170, 23);
            this.dbServiceComboBox.TabIndex = 15;
            this.dbServiceComboBox.Visible = false;

            // loadButton
            this.loadButton.Text = "Load Services";
            this.loadButton.Location = new Point(305, 250);
            this.loadButton.Size = new Size(75, 23);
            this.loadButton.TabIndex = 16;
            this.loadButton.BackColor = Color.FromArgb(0, 122, 204);
            this.loadButton.ForeColor = Color.White;
            this.loadButton.FlatStyle = FlatStyle.Flat;
            this.loadButton.FlatAppearance.BorderSize = 0;
            this.loadButton.Visible = false;
            this.loadButton.Click += LoadButton_Click;

            // namespaceLabel
            this.namespaceLabel.Text = "Namespace:";
            this.namespaceLabel.Location = new Point(20, 280);
            this.namespaceLabel.Size = new Size(100, 23);
            this.namespaceLabel.TabIndex = 17;
            this.namespaceLabel.TextAlign = ContentAlignment.MiddleLeft;
            this.namespaceLabel.Visible = false;

            // namespaceTextBox
            this.namespaceTextBox.Location = new Point(130, 280);
            this.namespaceTextBox.Size = new Size(250, 23);
            this.namespaceTextBox.TabIndex = 18;
            this.namespaceTextBox.Visible = false;

            // usernameLabel
            this.usernameLabel.Text = "Username:";
            this.usernameLabel.Location = new Point(20, 310);
            this.usernameLabel.Size = new Size(100, 23);
            this.usernameLabel.TabIndex = 19;
            this.usernameLabel.TextAlign = ContentAlignment.MiddleLeft;

            // usernameTextBox
            this.usernameTextBox.Location = new Point(130, 310);
            this.usernameTextBox.Size = new Size(250, 23);
            this.usernameTextBox.TabIndex = 20;

            // passwordLabel
            this.passwordLabel.Text = "Password:";
            this.passwordLabel.Location = new Point(20, 340);
            this.passwordLabel.Size = new Size(100, 23);
            this.passwordLabel.TabIndex = 21;
            this.passwordLabel.TextAlign = ContentAlignment.MiddleLeft;

            // passwordTextBox
            this.passwordTextBox.Location = new Point(130, 340);
            this.passwordTextBox.Size = new Size(250, 23);
            this.passwordTextBox.TabIndex = 22;
            this.passwordTextBox.PasswordChar = '*';

            // savePasswordCheckBox
            this.savePasswordCheckBox.Text = "Save Password";
            this.savePasswordCheckBox.Location = new Point(130, 370);
            this.savePasswordCheckBox.Size = new Size(250, 23);
            this.savePasswordCheckBox.TabIndex = 23;
            this.savePasswordCheckBox.CheckAlign = ContentAlignment.MiddleLeft;

            // connectButton
            this.connectButton.Text = "Connect";
            this.connectButton.Size = new Size(100, 30);
            this.connectButton.Location = new Point(130, 400);
            this.connectButton.TabIndex = 24;
            this.connectButton.BackColor = Color.FromArgb(0, 122, 204);
            this.connectButton.ForeColor = Color.White;
            this.connectButton.FlatStyle = FlatStyle.Flat;
            this.connectButton.FlatAppearance.BorderSize = 0;
            this.connectButton.Click += ConnectButton_Click;

            // cancelButton
            this.cancelButton.Text = "Cancel";
            this.cancelButton.Size = new Size(100, 30);
            this.cancelButton.Location = new Point(280, 400);
            this.cancelButton.TabIndex = 25;
            this.cancelButton.BackColor = Color.FromArgb(100, 100, 100);
            this.cancelButton.ForeColor = Color.White;
            this.cancelButton.FlatStyle = FlatStyle.Flat;
            this.cancelButton.FlatAppearance.BorderSize = 0;
            this.cancelButton.Click += (s, e) =>
            {
                this.DialogResult = DialogResult.Cancel;
                this.Close();
            };

            // loadingLabel
            this.loadingLabel.Text = "Connecting...";
            this.loadingLabel.Location = new Point(130, 400);
            this.loadingLabel.Size = new Size(250, 23);
            this.loadingLabel.TabIndex = 26;
            this.loadingLabel.TextAlign = ContentAlignment.MiddleLeft;
            this.loadingLabel.Visible = false;

            // loadingProgressBar
            this.loadingProgressBar.Location = new Point(130, 430);
            this.loadingProgressBar.Size = new Size(250, 23);
            this.loadingProgressBar.TabIndex = 27;
            this.loadingProgressBar.Style = ProgressBarStyle.Marquee;
            this.loadingProgressBar.Visible = false;

            // DBConnectDialog
            this.Text = "Connect to Database";
            this.ClientSize = new Size(400, 470);
            this.Controls.Add(this.headerPanel);
            this.Controls.Add(this.dbTypeLabel);
            this.Controls.Add(this.dbTypeComboBox);
            this.Controls.Add(this.dbNameLabel);
            this.Controls.Add(this.dbNameComboBox);
            this.Controls.Add(this.dbNameHintLabel);
            this.Controls.Add(this.bootstrapRadioButton);
            this.Controls.Add(this.readOnlyRadioButton);
            this.Controls.Add(this.connectionTypeLabel);
            this.Controls.Add(this.connectionTypeComboBox);
            this.Controls.Add(this.ldapServerLabel);
            this.Controls.Add(this.ldapServerTextBox);
            this.Controls.Add(this.contextLabel);
            this.Controls.Add(this.contextTextBox);
            this.Controls.Add(this.dbServiceLabel);
            this.Controls.Add(this.dbServiceComboBox);
            this.Controls.Add(this.loadButton);
            this.Controls.Add(this.namespaceLabel);
            this.Controls.Add(this.namespaceTextBox);
            this.Controls.Add(this.usernameLabel);
            this.Controls.Add(this.usernameTextBox);
            this.Controls.Add(this.passwordLabel);
            this.Controls.Add(this.passwordTextBox);
            this.Controls.Add(this.savePasswordCheckBox);
            this.Controls.Add(this.connectButton);
            this.Controls.Add(this.cancelButton);
            this.Controls.Add(this.loadingLabel);
            this.Controls.Add(this.loadingProgressBar);
            this.FormBorderStyle = FormBorderStyle.None;
            this.StartPosition = FormStartPosition.Manual;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ShowInTaskbar = false;
            this.AcceptButton = this.connectButton;
            this.CancelButton = this.cancelButton;
            this.BackColor = Color.FromArgb(240, 240, 245);
            this.Padding = new Padding(1);

            this.headerPanel.ResumeLayout(false);
            this.ResumeLayout(false);
            this.PerformLayout();

            // Load database connections asynchronously so an unreachable network
            // tnsnames.ora (or IFILE target) cannot freeze the dialog
            BeginLoadDatabaseConnections();

            // Update UI based on initial radio button selection
            UpdateUIForConnectionType();
        }

        private void ConnectionTypeRadioButton_CheckedChanged(object? sender, EventArgs e)
        {
            if (sender is RadioButton rb && rb.Checked)
            {
                UpdateUIForConnectionType();
            }
        }

        private void ConnectionTypeComboBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            UpdateUIForConnectionType();
        }

        private void LoadButton_Click(object? sender, EventArgs e)
        {
            // Load available DB services from LDAP directory
            if (string.IsNullOrEmpty(ldapServerTextBox.Text))
            {
                ShowMessage("Please enter LDAP Server address first", "Error");
                return;
            }

            if (string.IsNullOrEmpty(contextTextBox.Text))
            {
                ShowMessage("Please enter LDAP Context first", "Error");
                return;
            }

            try
            {
                dbServiceComboBox.Items.Clear();
                ldapServiceDescriptors.Clear();
                loadButton.Enabled = false;
                loadButton.Text = "Loading...";
                this.Refresh();

                var services = QueryLdapServices(ldapServerTextBox.Text, contextTextBox.Text);

                if (services.Count > 0)
                {
                    foreach (var service in services)
                    {
                        dbServiceComboBox.Items.Add(service.Name);
                        if (!string.IsNullOrWhiteSpace(service.Descriptor))
                        {
                            ldapServiceDescriptors[service.Name] = service.Descriptor;
                        }
                    }
                    dbServiceComboBox.SelectedIndex = 0;
                    ShowMessage($"Found {services.Count} database services in LDAP.", "Success");
                }
                else
                {
                    ShowMessage("No database services found in LDAP directory. Please enter DB Service manually.", "Info");
                }
            }
            catch (Exception ex)
            {
                ShowMessage($"Error loading LDAP services:\n{ex.Message}", "Error");
            }
            finally
            {
                loadButton.Enabled = true;
                loadButton.Text = "Load Services";
                this.Refresh();
            }
        }

        private List<LdapServiceInfo> QueryLdapServices(string ldapServers, string context)
        {
            Dictionary<string, string?> services = new(StringComparer.OrdinalIgnoreCase);
            List<string> errors = new();
            List<LdapEndpoint> endpoints = ParseLdapEndpoints(ldapServers);

            if (endpoints.Count == 0)
            {
                throw new InvalidOperationException("No valid LDAP server endpoints were found. Use host, host:port, or host:port:sslPort.");
            }

            foreach (var endpoint in endpoints)
            {
                try
                {
                    foreach (var service in QueryLdapServices(endpoint, context))
                    {
                        services[service.Name] = service.Descriptor;
                    }
                }
                catch (Exception ex)
                {
                    string endpointLabel = endpoint.UseSsl
                        ? $"{endpoint.Host}:{endpoint.Port} (SSL)"
                        : $"{endpoint.Host}:{endpoint.Port}";
                    string error = $"{endpointLabel}: {ex.Message}";
                    errors.Add(error);
                    Debug.Log($"LDAP query failed for {endpointLabel}: {ex}");
                }
            }

            if (services.Count == 0 && errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            return services
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new LdapServiceInfo(kvp.Key, kvp.Value))
                .ToList();
        }

        private List<LdapServiceInfo> QueryLdapServices(LdapEndpoint endpoint, string context)
        {
            List<LdapServiceInfo> services = new();
            string ldapUrl = $"LDAP://{endpoint.Host}:{endpoint.Port}/{context}";

            using DirectoryEntry entry = new(ldapUrl);
            entry.AuthenticationType = endpoint.UseSsl
                ? AuthenticationTypes.Anonymous | AuthenticationTypes.SecureSocketsLayer
                : AuthenticationTypes.Anonymous;

            using DirectorySearcher searcher = new(entry);
            searcher.Filter = "(objectClass=orclNetService)";
            searcher.SearchScope = SearchScope.Subtree;
            searcher.PageSize = 1000;
            searcher.PropertiesToLoad.Add("cn");
            searcher.PropertiesToLoad.Add("orclNetDescString");

            using SearchResultCollection results = searcher.FindAll();

            foreach (SearchResult result in results)
            {
                if (!result.Properties.Contains("cn"))
                {
                    continue;
                }

                foreach (var value in result.Properties["cn"])
                {
                    string? name = GetLdapPropertyString(value);
                    if (!string.IsNullOrWhiteSpace(name) && !name.Contains("_", StringComparison.Ordinal))
                    {
                        string? descriptor = result.Properties.Contains("orclNetDescString") && result.Properties["orclNetDescString"].Count > 0
                            ? GetLdapPropertyString(result.Properties["orclNetDescString"][0])
                            : null;
                        services.Add(new LdapServiceInfo(name, descriptor));
                    }
                }
            }

            return services;
        }

        private static string? GetLdapPropertyString(object? value)
        {
            if (value == null)
            {
                return null;
            }

            if (value is string stringValue)
            {
                return stringValue.Trim();
            }

            if (value is byte[] bytes)
            {
                string decodedValue = Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
                if (!string.IsNullOrWhiteSpace(decodedValue))
                {
                    return decodedValue;
                }

                decodedValue = Encoding.ASCII.GetString(bytes).TrimEnd('\0').Trim();
                return string.IsNullOrWhiteSpace(decodedValue) ? null : decodedValue;
            }

            return value.ToString()?.Trim();
        }

        private List<LdapEndpoint> ParseLdapEndpoints(string ldapServers)
        {
            List<LdapEndpoint> endpoints = new();

            foreach (string rawEntry in ldapServers.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string entry = rawEntry;
                bool useSsl = false;

                if (entry.StartsWith("LDAP://", StringComparison.OrdinalIgnoreCase))
                {
                    entry = entry.Substring("LDAP://".Length);
                }
                else if (entry.StartsWith("LDAPS://", StringComparison.OrdinalIgnoreCase))
                {
                    entry = entry.Substring("LDAPS://".Length);
                    useSsl = true;
                }

                entry = entry.Trim('/');
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                string[] parts = entry.Split(':', StringSplitOptions.TrimEntries);
                string host = parts[0];
                if (string.IsNullOrWhiteSpace(host))
                {
                    continue;
                }

                if (parts.Length == 1)
                {
                    endpoints.Add(new LdapEndpoint(host, useSsl ? 636 : 389, useSsl));
                    continue;
                }

                if (parts.Length == 2 && int.TryParse(parts[1], out int port))
                {
                    endpoints.Add(new LdapEndpoint(host, port, useSsl));
                    continue;
                }

                if (parts.Length >= 3)
                {
                    bool added = false;

                    if (int.TryParse(parts[1], out int ldapPort) && ldapPort > 0)
                    {
                        endpoints.Add(new LdapEndpoint(host, ldapPort, false));
                        added = true;
                    }

                    if (int.TryParse(parts[2], out int sslPort) && sslPort > 0)
                    {
                        endpoints.Add(new LdapEndpoint(host, sslPort, true));
                        added = true;
                    }

                    if (added)
                    {
                        continue;
                    }
                }

                if (!useSsl)
                {
                    endpoints.Add(new LdapEndpoint(host, 389, false));
                }
                else
                {
                    endpoints.Add(new LdapEndpoint(host, 636, true));
                }
            }

            return endpoints;
        }

        private readonly record struct LdapEndpoint(string Host, int Port, bool UseSsl);
        private readonly record struct LdapServiceInfo(string Name, string? Descriptor);

        private void UpdateUIForConnectionType()
        {
            bool isSam = dbTypeComboBox.SelectedItem?.ToString() == SamProxyType;
            // SAM runs inside App Designer's own signed-on session: no credentials, no
            // bootstrap/read-only distinction, and %Table() handles schema qualification.
            bool isReadOnly = !isSam && readOnlyRadioButton.Checked;
            bool isOracle = dbTypeComboBox.SelectedItem?.ToString() == OracleType;
            string? connectionType = connectionTypeComboBox.SelectedItem?.ToString();
            bool isLdap = isOracle && connectionType == "LDAP";

            bool showTnsWarning = isOracle && !isLdap && tnsFailedIncludeCount > 0;
            if (showTnsWarning)
            {
                dbNameHintLabel.Text = tnsFailedIncludeCount == 1
                    ? "1 tnsnames include file could not be read — see Debug Log"
                    : $"{tnsFailedIncludeCount} tnsnames include files could not be read — see Debug Log";
                dbNameHintLabel.ForeColor = Color.DarkOrange;
            }
            dbNameHintLabel.Visible = showTnsWarning;

            // DB Name is replaced by the DB Service combo in LDAP mode
            dbNameLabel.Visible = !isLdap;
            dbNameComboBox.Visible = !isLdap;
            // The SAM session's database is a fact, not a choice — show it, don't let it change
            dbNameComboBox.Enabled = !isSam && !isLoadingConnections;
            connectionTypeLabel.Visible = isOracle;
            connectionTypeComboBox.Visible = isOracle;
            namespaceLabel.Visible = isReadOnly;
            namespaceTextBox.Visible = isReadOnly;
            ldapServerLabel.Visible = isLdap;
            ldapServerTextBox.Visible = isLdap;
            contextLabel.Visible = isLdap;
            contextTextBox.Visible = isLdap;
            dbServiceLabel.Visible = isLdap;
            dbServiceComboBox.Visible = isLdap;
            loadButton.Visible = isLdap;

            bootstrapRadioButton.Visible = !isSam;
            readOnlyRadioButton.Visible = !isSam;
            usernameLabel.Visible = !isSam;
            usernameTextBox.Visible = !isSam;
            passwordLabel.Visible = !isSam;
            passwordTextBox.Visible = !isSam;

            // For SAM there is no password to protect — the checkbox instead governs whether
            // the SAM choice is remembered for this database (and so auto-connects next time).
            savePasswordCheckBox.Text = isSam ? "Remember this connection" : "Save Password";

            if (!isOracle && connectionTypeComboBox.SelectedItem?.ToString() != "Standard")
            {
                connectionTypeComboBox.SelectedItem = "Standard";
            }

            if (isReadOnly)
            {
                UpdateNamespaceForSqlServer();
            }

            ApplyFormLayout(isLdap, isReadOnly, isOracle, isSam);
        }

        private void ApplyFormLayout(bool isLdap, bool isReadOnly, bool isOracle, bool isSam)
        {
            const int labelX = 20;
            const int fieldX = 130;
            const int rowHeight = 30;
            const int buttonYGap = 18;
            const int progressYGap = 34;
            const int bottomPadding = 62;

            // dbType row stays at y=50; dynamic rows begin at y=80.
            int nextRowY = 80;

            if (!isLdap)
            {
                dbNameLabel.Location = new Point(labelX, nextRowY);
                dbNameComboBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;

                if (dbNameHintLabel.Visible)
                {
                    dbNameHintLabel.Location = new Point(fieldX, nextRowY - 6);
                    nextRowY += 30;
                }
            }

            if (!isSam)
            {
                bootstrapRadioButton.Location = new Point(fieldX + 8, nextRowY);
                readOnlyRadioButton.Location = new Point(fieldX + 98, nextRowY);
                nextRowY += rowHeight;
            }

            if (isOracle)
            {
                connectionTypeLabel.Location = new Point(labelX, nextRowY);
                connectionTypeComboBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;
            }

            if (isLdap)
            {
                ldapServerLabel.Location = new Point(labelX, nextRowY);
                ldapServerTextBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;

                contextLabel.Location = new Point(labelX, nextRowY);
                contextTextBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;

                dbServiceLabel.Location = new Point(labelX, nextRowY);
                dbServiceComboBox.Location = new Point(fieldX, nextRowY);
                loadButton.Location = new Point(fieldX + 175, nextRowY);
                nextRowY += rowHeight;
            }

            if (isReadOnly)
            {
                namespaceLabel.Location = new Point(labelX, nextRowY);
                namespaceTextBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;
            }

            if (!isSam)
            {
                usernameLabel.Location = new Point(labelX, nextRowY);
                usernameTextBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;

                passwordLabel.Location = new Point(labelX, nextRowY);
                passwordTextBox.Location = new Point(fieldX, nextRowY);
                nextRowY += rowHeight;
            }

            savePasswordCheckBox.Location = new Point(fieldX, nextRowY);

            int buttonY = nextRowY + buttonYGap;
            connectButton.Location = new Point(130, buttonY);
            cancelButton.Location = new Point(280, buttonY);
            loadingLabel.Location = new Point(fieldX, buttonY);
            loadingProgressBar.Location = new Point(fieldX, buttonY + progressYGap);

            this.ClientSize = new Size(400, buttonY + bottomPadding);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            // Center on owner window
            if (owner != IntPtr.Zero)
            {
                WindowHelper.CenterFormOnWindow(this, owner);
            }

            // Create the mouse handler if this is a modal dialog
            if (this.Modal && owner != IntPtr.Zero)
            {
                mouseHandler = new DialogHelper.ModalDialogMouseHandler(this, headerPanel, owner);
            }

            // Set focus to password field if settings were loaded
            if (settingsLoaded && !string.IsNullOrEmpty(usernameTextBox.Text))
            {
                this.BeginInvoke(new Action(() => passwordTextBox.Focus()));
            }

        }

        private void DbTypeComboBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (dbTypeComboBox.SelectedItem is string dbType)
            {
                connectionTypeComboBox.SelectedIndexChanged -= ConnectionTypeComboBox_SelectedIndexChanged;
                connectionTypeComboBox.Items.Clear();

                switch (dbType)
                {
                    case OracleType:
                        connectionTypeComboBox.Items.Add("Standard");
                        connectionTypeComboBox.Items.Add("LDAP");
                        connectionTypeComboBox.SelectedItem = "Standard";
                        LoadOracleTnsNames();
                        break;
                    case SqlServerType:
                        connectionTypeComboBox.Items.Add("Standard");
                        connectionTypeComboBox.SelectedItem = "Standard";
                        LoadSqlServerDsns();
                        break;
                    case SamProxyType:
                        connectionTypeComboBox.Items.Add("Standard");
                        connectionTypeComboBox.SelectedItem = "Standard";
                        LoadSamProxyDbName();
                        break;
                }

                connectionTypeComboBox.SelectedIndexChanged += ConnectionTypeComboBox_SelectedIndexChanged;

                // Update UI based on the new database type selection
                UpdateUIForConnectionType();
            }
        }

        private void LoadOracleTnsNames()
        {
            dbNameComboBox.Items.Clear();
            dbNameComboBox.Items.AddRange(oracleNames.ToArray());

            if (dbNameComboBox.Items.Count > 0)
            {
                dbNameComboBox.SelectedIndex = 0;
            }
        }

        private void LoadSqlServerDsns()
        {
            dbNameComboBox.Items.Clear();
            dbNameComboBox.Items.AddRange(sqlServerDsns.ToArray());

            if (dbNameComboBox.Items.Count > 0)
            {
                dbNameComboBox.SelectedIndex = 0;
            }
        }

        /// <summary>
        /// Populates the DB Name combo with the single database the App Designer session is
        /// signed on to. There is nothing to choose — the combo is disabled in SAM mode — but
        /// it stays a combo so the selection change still drives settings apply / auto-connect.
        /// </summary>
        private void LoadSamProxyDbName()
        {
            dbNameComboBox.Items.Clear();

            string? samDbName = appDesignerProcess?.DBName;
            if (string.IsNullOrWhiteSpace(samDbName))
            {
                return;
            }

            dbNameComboBox.Items.Add(samDbName);
            dbNameComboBox.SelectedIndex = 0;
        }

        /// <summary>
        /// Loads all available database connections for smart detection
        /// </summary>
        private void LoadAllDatabaseConnections()
        {
            try
            {
                // Load Oracle TNS entries (follows IFILE includes; the managed driver does not)
                var tnsResult = OracleDbConnection.GetTnsEntries();
                oracleNames = tnsResult.Entries.Select(e => e.Alias).ToList();

                tnsServiceDescriptors.Clear();
                foreach (var entry in tnsResult.Entries)
                {
                    // Only aliases from IFILE includes need descriptor-based connection;
                    // aliases in the main tnsnames.ora resolve through the driver as before
                    if (entry.FromInclude)
                    {
                        tnsServiceDescriptors.TryAdd(entry.Alias, entry.Descriptor);
                    }
                }
                tnsFailedIncludeCount = tnsResult.FailedIncludes.Count;

                // Load SQL Server DSNs (both System and User)
                sqlServerDsns = SqlServerDbConnection.GetAvailableDsns();
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error loading database connections: {ex.Message}");

                // Fallback to empty lists
                oracleNames = new List<string>();
                sqlServerDsns = new List<string>();
                tnsServiceDescriptors.Clear();
                tnsFailedIncludeCount = 0;
            }
        }

        /// <summary>
        /// Starts loading TNS names and DSNs on a background task so file reads on
        /// unreachable network paths cannot block the UI thread. The dropdown is
        /// disabled until the load completes.
        /// </summary>
        private void BeginLoadDatabaseConnections()
        {
            isLoadingConnections = true;
            dbNameComboBox.Enabled = false;
            dbNameComboBox.Text = "Loading...";
            connectButton.Enabled = false;

            // The constructor runs on the thread that will pump this dialog's messages,
            // so its synchronization context marshals the continuation back correctly
            var uiScheduler = SynchronizationContext.Current != null
                ? TaskScheduler.FromCurrentSynchronizationContext()
                : TaskScheduler.Current;

            Task.Run(() => LoadAllDatabaseConnections())
                .ContinueWith(_ => OnDatabaseConnectionsLoaded(), uiScheduler);
        }

        private void OnDatabaseConnectionsLoaded()
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            // Defense-in-depth: if the continuation landed on a thread other than
            // the one that owns this dialog's handle (possible when the dialog is
            // constructed off the main UI thread, e.g. via the command palette),
            // marshal back before touching any controls.
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(OnDatabaseConnectionsLoaded));
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                return;
            }

            isLoadingConnections = false;
            dbNameComboBox.Enabled = true;
            dbNameComboBox.Text = string.Empty;
            connectButton.Enabled = true;

            string? dbType = dbTypeComboBox.SelectedItem?.ToString();
            if (dbType == OracleType)
            {
                LoadOracleTnsNames();
            }
            else if (dbType == SqlServerType)
            {
                LoadSqlServerDsns();
            }

            if (!string.IsNullOrEmpty(pendingDefaultDbName))
            {
                SelectDatabaseByName(pendingDefaultDbName);
            }

            // Re-evaluate the include-failure hint now that load results are known
            UpdateUIForConnectionType();
        }

        /// <summary>
        /// Updates namespace behavior for SQL Server read-only connections
        /// </summary>
        private void UpdateNamespaceForSqlServer()
        {
            string? dbType = dbTypeComboBox.SelectedItem?.ToString();

            if (dbType == "SQL Server" && readOnlyRadioButton.Checked)
            {
                // For SQL Server read-only connections, set namespace to database name and make it read-only
                namespaceTextBox.ReadOnly = true;
                namespaceTextBox.Text = dbNameComboBox.Text ?? "";
                namespaceTextBox.BackColor = SystemColors.Control; // Visual indication it's read-only
            }
            else
            {
                // For Oracle or non-read-only connections, allow namespace editing
                namespaceTextBox.ReadOnly = false;
                namespaceTextBox.BackColor = SystemColors.Window; // Normal editable appearance
            }
        }

        private void DbNameComboBox_SelectedIndexChanged(object? sender, EventArgs e)
        {
            // Apply saved settings for the selected database
            string dbName = dbNameComboBox.Text;
            if (!string.IsNullOrEmpty(dbName))
            {
                settingsLoaded = ApplySettingsForDatabase(dbName);

                // Update namespace for SQL Server read-only connections when DB name changes
                UpdateNamespaceForSqlServer();

                bool isSam = dbTypeComboBox.SelectedItem?.ToString() == SamProxyType;

                // Auto-connect on initial load once the saved settings are complete enough to
                // connect unattended. For Oracle/SQL Server that means saved credentials; SAM
                // has none, so a remembered SAM choice is complete by itself.
                bool savedSettingsAreComplete = isSam
                    || (!string.IsNullOrEmpty(passwordTextBox.Text) && !string.IsNullOrEmpty(usernameTextBox.Text));

                if (isInitialLoad && settingsLoaded && savedSettingsAreComplete)
                {
                    // Check if namespace is required but missing
                    if (!isSam && readOnlyRadioButton.Checked && string.IsNullOrEmpty(namespaceTextBox.Text))
                        return;
                    if (connectionTypeComboBox.SelectedItem?.ToString() == "LDAP" && (string.IsNullOrEmpty(ldapServerTextBox.Text) || string.IsNullOrEmpty(contextTextBox.Text)))
                        return;

                    // Only attempt the auto-connect once — clear the flag now so re-entrant
                    // SelectedIndexChanged events during load can't schedule it again
                    isInitialLoad = false;

                    StartAutoConnectCountdown();
                }
            }
        }

        private void StartAutoConnectCountdown()
        {
            autoConnectSecondsLeft = AutoConnectDelaySeconds;
            UpdateAutoConnectCountdownText();

            autoConnectTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            autoConnectTimer.Tick += AutoConnectTimer_Tick;
            autoConnectTimer.Start();
            Application.AddMessageFilter(this);
        }

        private void AutoConnectTimer_Tick(object? sender, EventArgs e)
        {
            autoConnectSecondsLeft--;
            if (autoConnectSecondsLeft > 0)
            {
                UpdateAutoConnectCountdownText();
                return;
            }

            StopAutoConnectCountdown();
            if (!isConnecting && !IsDisposed)
            {
                ConnectButton_Click(null, EventArgs.Empty);
            }
        }

        private void UpdateAutoConnectCountdownText()
        {
            connectButton.Text = $"Connect ({autoConnectSecondsLeft})";
            headerLabel.Text = "Connecting with saved settings — click or press a key to cancel";
        }

        private void StopAutoConnectCountdown()
        {
            if (autoConnectTimer == null)
                return;

            Application.RemoveMessageFilter(this);
            autoConnectTimer.Stop();
            autoConnectTimer.Dispose();
            autoConnectTimer = null;

            connectButton.Text = "Connect";
            headerLabel.Text = "Database Connection";
        }

        /// <summary>
        /// Installed only while the auto-connect countdown runs: any click or key press in
        /// this dialog cancels it. Never consumes the message, so the input still lands.
        /// </summary>
        public bool PreFilterMessage(ref Message m)
        {
            const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
            const int WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;

            if ((m.Msg is WM_KEYDOWN or WM_SYSKEYDOWN or WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                && Control.FromChildHandle(m.HWnd)?.FindForm() == this)
            {
                StopAutoConnectCountdown();
            }

            return false;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopAutoConnectCountdown();
            base.OnFormClosed(e);
        }

        /// <summary>
        /// Shows a message owned by this dialog (it is already modal over App Designer, so it
        /// is the right owner and the message can be shown synchronously).
        /// </summary>
        private void ShowMessage(string message, string title)
        {
            new MessageBoxDialog(message, title, MessageBoxButtons.OK, Handle).ShowDialog(this);
        }

        private void SetConnectingState(bool isConnecting)
        {
            this.isConnecting = isConnecting;

            // Update UI controls
            dbTypeComboBox.Enabled = !isConnecting;
            // The SAM session's database is fixed, so it stays disabled even when idle
            bool isSam = dbTypeComboBox.SelectedItem?.ToString() == SamProxyType;
            dbNameComboBox.Enabled = !isConnecting && !isSam && !isLoadingConnections;
            bootstrapRadioButton.Enabled = !isConnecting;
            readOnlyRadioButton.Enabled = !isConnecting;
            connectionTypeComboBox.Enabled = !isConnecting;
            ldapServerTextBox.Enabled = !isConnecting;
            contextTextBox.Enabled = !isConnecting;
            dbServiceComboBox.Enabled = !isConnecting;
            loadButton.Enabled = !isConnecting;
            namespaceTextBox.Enabled = !isConnecting;
            usernameTextBox.Enabled = !isConnecting;
            passwordTextBox.Enabled = !isConnecting;
            savePasswordCheckBox.Enabled = !isConnecting;
            connectButton.Enabled = !isConnecting;
            cancelButton.Enabled = !isConnecting;

            // Show/hide loading indicator
            loadingLabel.Visible = isConnecting;
            loadingProgressBar.Visible = isConnecting;

            // Force UI update
            this.Update();
        }

        /// <summary>
        /// Returns the Data Source to hand to ODP.NET: the full connect descriptor for
        /// aliases that came from a tnsnames.ora IFILE include (the managed driver
        /// cannot resolve those), otherwise the alias unchanged.
        /// </summary>
        private string ResolveOracleDataSource()
        {
            string alias = dbNameComboBox.Text;
            if (tnsServiceDescriptors.TryGetValue(alias, out string? descriptor) && !string.IsNullOrWhiteSpace(descriptor))
            {
                Debug.Log($"Oracle connection for '{alias}' using descriptor resolved from a tnsnames.ora include.");
                return descriptor;
            }
            Debug.Log($"Oracle connection for '{alias}' using alias data source.");
            return alias;
        }

        private async void ConnectButton_Click(object? sender, EventArgs e)
        {
            if (isConnecting)
                return;

            StopAutoConnectCountdown();

            string? dbType = dbTypeComboBox.SelectedItem?.ToString();
            bool isSam = dbType == SamProxyType;

            // Get connection mode from radio buttons
            bool isReadOnly = !isSam && readOnlyRadioButton.Checked;

            // Get connection type from dropdown
            string? connType = connectionTypeComboBox.SelectedItem?.ToString();
            bool isLdap = !isSam && connType == "LDAP";

            if (string.IsNullOrEmpty(dbType))
            {
                ShowMessage("Please select a database type", "Error");
                return;
            }

            string username = isSam ? string.Empty : usernameTextBox.Text;
            string password = isSam ? string.Empty : passwordTextBox.Text;

            // SAM borrows App Designer's already-authenticated session, so there are no
            // credentials to validate here.
            if (!isSam && (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)))
            {
                ShowMessage("Please enter username and password", "Error");
                return;
            }

            // Validate connection-type-specific requirements
            string? connectionString = null;
            string? namespaceForConnection = null;
            string saveKey = isLdap ? dbServiceComboBox.Text : dbNameComboBox.Text;

            try
            {
                if (isSam)
                {
                    // No connection string: SqlProxyDbConnection brokers SQL through the
                    // App Designer process's own signed-on SAM session.
                    if (appDesignerProcess == null)
                    {
                        ShowMessage("No App Designer session is available to proxy through", "Error");
                        return;
                    }

                    // The DB name is read from the App Designer caption and is only present
                    // once signed on — which SAM requires anyway. Without it we would also
                    // have no key to save settings under.
                    if (string.IsNullOrWhiteSpace(saveKey))
                    {
                        ShowMessage("App Designer is not signed on to a database yet", "Error");
                        return;
                    }
                }
                else if (isLdap)
                {
                    // LDAP-specific validation
                    if (string.IsNullOrEmpty(ldapServerTextBox.Text) || string.IsNullOrEmpty(contextTextBox.Text) || string.IsNullOrEmpty(dbServiceComboBox.Text))
                    {
                        ShowMessage("For LDAP connection, please enter LDAP Server, Context, and select DB Service", "Error");
                        return;
                    }

                    string dataSource = dbServiceComboBox.Text;
                    if (ldapServiceDescriptors.TryGetValue(dbServiceComboBox.Text, out string? descriptor) && !string.IsNullOrWhiteSpace(descriptor))
                    {
                        dataSource = descriptor;
                    }

                    // Connect with the resolved descriptor when available so ODP.NET does not
                    // need separate ldap.ora / LDAPsettings configuration at runtime.
                    connectionString = $"Data Source={dataSource};User Id={username};Password={password};";
                    
                    // For Read Only + LDAP, also set the namespace
                    if (isReadOnly && !string.IsNullOrEmpty(namespaceTextBox.Text))
                    {
                        namespaceForConnection = namespaceTextBox.Text;
                    }

                    Debug.Log($"Using LDAP Oracle connection for service '{dbServiceComboBox.Text}' with {(dataSource == dbServiceComboBox.Text ? "alias" : "resolved descriptor")} data source.");
                }
                else if (isReadOnly)
                {
                    // Standard connection with Read Only User
                    string @namespace = namespaceTextBox.Text;
                    if (string.IsNullOrEmpty(@namespace))
                    {
                        ShowMessage("Please enter a namespace for Read Only User", "Error");
                        return;
                    }

                    if (dbType == "Oracle")
                    {
                        connectionString = $"Data Source={ResolveOracleDataSource()};User Id={username};Password={password};";
                        namespaceForConnection = @namespace;
                    }
                    else if (dbType == "SQL Server")
                    {
                        connectionString = $"DSN={dbNameComboBox.Text};UID={username};PWD={password};";
                        namespaceForConnection = @namespace;
                    }
                }
                else
                {
                    // Bootstrap connection
                    if (string.IsNullOrEmpty(dbNameComboBox.Text))
                    {
                        ShowMessage("Please select a database name", "Error");
                        return;
                    }

                    if (dbType == "Oracle")
                    {
                        connectionString = $"Data Source={ResolveOracleDataSource()};User Id={username};Password={password};";
                    }
                    else if (dbType == "SQL Server")
                    {
                        connectionString = $"DSN={dbNameComboBox.Text};UID={username};PWD={password};";
                    }
                }

                if (!isSam && string.IsNullOrEmpty(connectionString))
                {
                    throw new NotSupportedException($"Database type '{dbType}' is not supported.");
                }

                SetConnectingState(true);

                // Run connection in background to keep UI responsive
                await Task.Run(() =>
                {
                    switch (dbType)
                    {
                        case OracleType:
                            DataManager = new OraclePeopleSoftDataManager(connectionString, namespaceForConnection);
                            break;
                        case SqlServerType:
                            DataManager = new SqlServerPeopleSoftDataManager(connectionString, namespaceForConnection);
                            break;
                        case SamProxyType:
                            DataManager = new SqlProxyDataManager(new SqlProxyDbConnection(() => AppDesignerSqlProxy.TryAttach(appDesignerProcess!)));
                            break;
                    }

                    if (DataManager == null)
                    {
                        throw new Exception("Failed to create data manager");
                    }

                    if (!DataManager.Connect())
                    {
                        string? detailedError = DataManager switch
                        {
                            OraclePeopleSoftDataManager oracleManager => oracleManager.LastConnectionError,
                            SqlServerPeopleSoftDataManager sqlServerManager => sqlServerManager.LastConnectionError,
                            SqlProxyDataManager sqlProxyManager => sqlProxyManager.LastConnectionError,
                            _ => null
                        };

                        throw new Exception(string.IsNullOrWhiteSpace(detailedError)
                            ? "Failed to connect to database"
                            : detailedError);
                    }

                    var toolsVersionString = DataManager.GetToolsVersion();
                    PeopleCodeParser.SelfHosted.PeopleCodeParser.ToolsRelease = new ToolsVersion(toolsVersionString);
                    ToolsVersion = toolsVersionString;
                });

                // Capture connection metadata for the Instances grid (no extra DB round-trips)
                if (isSam)
                {
                    ConnectionDescription = "App Designer SAM session";
                }
                else
                {
                    string mode = isReadOnly ? "Read-only" : "Bootstrap";
                    ConnectionDescription = string.IsNullOrWhiteSpace(username)
                        ? mode
                        : $"{mode} as {username.ToUpperInvariant()}";
                }

                SettingsKey = saveKey;

                // For SAM the checkbox governs whether the choice is remembered at all; an
                // unremembered SAM connection leaves no saved type, so next launch prompts.
                if (isSam && !savePasswordCheckBox.Checked)
                {
                    ForgetSamSettingsForDatabase(saveKey);
                    DialogResult = DialogResult.OK;
                    Close();
                    return;
                }

                string? encryptedPassword = savePasswordCheckBox.Checked && !isSam ? EncryptPassword(password, saveKey) : null;
                SaveSettingsForDatabase(
                    saveKey,
                    dbType,
                    isReadOnly,
                    isLdap,
                    ldapServerTextBox.Text,
                    contextTextBox.Text,
                    dbServiceComboBox.Text,
                    isLdap && ldapServiceDescriptors.TryGetValue(dbServiceComboBox.Text, out string? savedDescriptor) ? savedDescriptor : string.Empty,
                    username,
                    namespaceForConnection ?? "",
                    encryptedPassword);

                // Close the dialog without showing a success message
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                ShowMessage($"Error connecting to database: {ex.Message}", "Error");
            }
            finally
            {
                SetConnectingState(false);
            }
        }

        /// <summary>
        /// Selects a database in the combo box by name with smart type detection
        /// </summary>
        /// <param name="dbName">The database name to select</param>
        private void SelectDatabaseByName(string dbName)
        {
            if (string.IsNullOrEmpty(dbName))
                return;

            // An explicitly saved type wins over list inference. Required for SAM, whose DB
            // name comes from the App Designer caption and is in neither the TNS nor DSN list.
            if (savedSettings != null
                && savedSettings.TryGetValue(dbName, out var savedForDb)
                && savedForDb.DbType == SamProxyType
                && dbTypeComboBox.Items.Contains(SamProxyType))
            {
                dbTypeComboBox.SelectedItem = SamProxyType;
                LoadSamProxyDbName();
                return;
            }

            // Smart detection: Check which database type contains this name
            bool foundInOracle = oracleNames.Any(name => name.Equals(dbName, StringComparison.OrdinalIgnoreCase));
            bool foundInSqlServer = sqlServerDsns.Any(dsn => dsn.Equals(dbName, StringComparison.OrdinalIgnoreCase));

            // Auto-select database type based on where the name was found
            if (foundInOracle && !foundInSqlServer)
            {
                // Found only in Oracle - select Oracle type
                dbTypeComboBox.SelectedIndex = 0; // Oracle
                LoadOracleTnsNames();

                // Select the specific database name
                for (int i = 0; i < dbNameComboBox.Items.Count; i++)
                {
                    if (dbNameComboBox.Items[i].ToString()?.Equals(dbName, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        dbNameComboBox.SelectedIndex = i;
                        return;
                    }
                }
            }
            else if (foundInSqlServer && !foundInOracle)
            {
                // Found only in SQL Server - select SQL Server type
                dbTypeComboBox.SelectedIndex = 1; // SQL Server
                LoadSqlServerDsns();

                // Select the specific database name
                for (int i = 0; i < dbNameComboBox.Items.Count; i++)
                {
                    if (dbNameComboBox.Items[i].ToString()?.Equals(dbName, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        dbNameComboBox.SelectedIndex = i;
                        return;
                    }
                }
            }
            else if (foundInOracle && foundInSqlServer)
            {
                // Found in both - prefer Oracle (existing behavior)
                dbTypeComboBox.SelectedIndex = 0; // Oracle
                LoadOracleTnsNames();

                // Select the specific database name
                for (int i = 0; i < dbNameComboBox.Items.Count; i++)
                {
                    if (dbNameComboBox.Items[i].ToString()?.Equals(dbName, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        dbNameComboBox.SelectedIndex = i;
                        return;
                    }
                }
            }
            else
            {
                // Not found in either - use fallback behavior (existing logic)
                // Search current combo box contents first
                for (int i = 0; i < dbNameComboBox.Items.Count; i++)
                {
                    if (dbNameComboBox.Items[i].ToString()?.Contains(dbName, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        dbNameComboBox.SelectedIndex = i;
                        return;
                    }
                }

                // If not found, add it to the current combo box
                if (!dbNameComboBox.Items.Contains(dbName))
                {
                    dbNameComboBox.Items.Add(dbName);
                    dbNameComboBox.SelectedItem = dbName;
                }
            }
        }

        #region Settings Management

        /// <summary>
        /// Loads all saved database connection settings
        /// </summary>
        private static void LoadAllSettings()
        {
            if (savedSettings != null)
                return;

            savedSettings = new Dictionary<string, DbConnectionSettings>();

            string settingsJson = Settings.Default.DbConnectionSettings;
            if (!string.IsNullOrEmpty(settingsJson))
            {
                try
                {
                    savedSettings = JsonSerializer.Deserialize<Dictionary<string, DbConnectionSettings>>(settingsJson);
                }
                catch
                {
                    // If settings are corrupt, use empty dictionary
                    savedSettings = new Dictionary<string, DbConnectionSettings>();
                }
            }
        }

        /// <summary>
        /// Saves all database connection settings
        /// </summary>
        private static void SaveAllSettings()
        {
            if (savedSettings == null)
                return;

            string settingsJson = JsonSerializer.Serialize(savedSettings);
            Settings.Default.DbConnectionSettings = settingsJson;
            Settings.Default.Save();
        }

        /// <summary>
        /// Saves connection settings for a specific database
        /// </summary>
        private void SaveSettingsForDatabase(string dbName, string dbType, bool isReadOnly, bool isLdap, string ldapServer, string context, string dbService, string ldapDescriptor, string username, string @namespace, string? encryptedPassword = null)
        {
            if (savedSettings == null)
                savedSettings = new Dictionary<string, DbConnectionSettings>();

            savedSettings[dbName] = new DbConnectionSettings(dbType, isReadOnly, isLdap, ldapServer, context, dbService, ldapDescriptor, username, @namespace, encryptedPassword);
            SaveAllSettings();
        }

        /// <summary>
        /// Stops a database from auto-connecting: drops its saved password, or, for a
        /// remembered App Designer Proxy choice (which has no password), the whole entry.
        /// Other settings such as username and namespace are kept. Only the given key is
        /// touched. Returns false when there was nothing saved to forget.
        /// </summary>
        public static bool ForgetSavedCredentials(string settingsKey)
        {
            LoadAllSettings();
            if (savedSettings == null || string.IsNullOrEmpty(settingsKey)
                || !savedSettings.TryGetValue(settingsKey, out var existing))
                return false;

            if (existing.DbType == SamProxyType)
            {
                savedSettings.Remove(settingsKey);
            }
            else if (!string.IsNullOrEmpty(existing.EncryptedPassword))
            {
                existing.EncryptedPassword = null;
            }
            else
            {
                return false;
            }

            SaveAllSettings();
            return true;
        }

        /// <summary>
        /// Drops a remembered SAM choice for a database, used when a SAM connection is made
        /// with "Remember this connection" unchecked. Only removes entries that are themselves
        /// SAM — an Oracle/SQL Server entry (which may hold a saved password) is left alone,
        /// since declining to remember SAM is not a request to discard other credentials.
        /// </summary>
        private void ForgetSamSettingsForDatabase(string dbName)
        {
            if (savedSettings == null || string.IsNullOrEmpty(dbName))
                return;

            if (savedSettings.TryGetValue(dbName, out var existing)
                && existing.DbType == SamProxyType
                && savedSettings.Remove(dbName))
            {
                SaveAllSettings();
            }
        }

        /// <summary>
        /// Applies saved settings for a specific database
        /// </summary>
        /// <returns>True if settings were successfully applied, false otherwise</returns>
        private bool ApplySettingsForDatabase(string dbName)
        {
            if (savedSettings == null)
                return false;

            string settingsKey = dbName;
            string legacyLdapKey = $"{dbName} (LDAP)";
            bool hasExactSettings = savedSettings.TryGetValue(settingsKey, out var settings);
            bool hasLegacyLdapSettings = savedSettings.TryGetValue(legacyLdapKey, out var legacyLdapSettings);

            if (hasLegacyLdapSettings && (!hasExactSettings || (settings != null && !settings.IsLdap)))
            {
                settingsKey = legacyLdapKey;
                settings = legacyLdapSettings;
            }
            else if (!hasExactSettings || settings == null)
            {
                return false;
            }

            if (settingsKey == legacyLdapKey && !settings.IsLdap)
            {
                settings.IsLdap = true;
                if (string.IsNullOrWhiteSpace(settings.DbService))
                {
                    settings.DbService = dbName;
                }
            }

            // Apply connection type based on settings
            if (settings.IsReadOnly)
            {
                readOnlyRadioButton.Checked = true; // Read Only User
            }
            else
            {
                bootstrapRadioButton.Checked = true; // Bootstrap
            }

            // Set username
            usernameTextBox.Text = settings.Username;

            // Set namespace
            namespaceTextBox.Text = settings.Namespace;

            // Restore LDAP-specific settings
            connectionTypeComboBox.SelectedItem = settings.IsLdap ? "LDAP" : "Standard";
            ldapServerTextBox.Text = settings.LdapServer;
            contextTextBox.Text = settings.Context;

            dbServiceComboBox.Items.Clear();
            ldapServiceDescriptors.Clear();
            if (settings.IsLdap && !string.IsNullOrWhiteSpace(settings.DbService))
            {
                dbServiceComboBox.Items.Add(settings.DbService);
                dbServiceComboBox.SelectedItem = settings.DbService;
                if (!string.IsNullOrWhiteSpace(settings.LdapDescriptor))
                {
                    ldapServiceDescriptors[settings.DbService] = settings.LdapDescriptor;
                }
            }

            // A saved SAM entry only exists because the user chose to remember it, and it
            // carries no password — reflect that in the (relabelled) checkbox and stop here.
            if (settings.DbType == SamProxyType)
            {
                passwordTextBox.Text = string.Empty;
                savePasswordCheckBox.Checked = true;
                UpdateUIForConnectionType();
                return true;
            }

            // Set password if it was saved
            if (!string.IsNullOrEmpty(settings.EncryptedPassword))
            {
                try
                {
                    passwordTextBox.Text = DecryptPassword(settings.EncryptedPassword, settingsKey);
                    savePasswordCheckBox.Checked = true;
                }
                catch
                {
                    try
                    {
                        passwordTextBox.Text = DecryptPassword(settings.EncryptedPassword, dbName);
                        savePasswordCheckBox.Checked = true;
                    }
                    catch
                    {
                        // If decryption fails, clear the password field
                        passwordTextBox.Text = string.Empty;
                        savePasswordCheckBox.Checked = false;
                    }
                }
            }
            else
            {
                passwordTextBox.Text = string.Empty;
                savePasswordCheckBox.Checked = false;
            }

            // Update UI based on connection type
            UpdateUIForConnectionType();

            return true;
        }

        #endregion

        #region Password Encryption

        /// <summary>
        /// Encrypts a password using Windows Data Protection API with database name as entropy
        /// </summary>
        /// <param name="password">The password to encrypt</param>
        /// <param name="dbName">Database name to use as entropy</param>
        /// <returns>Base64 encoded encrypted password</returns>
        private string EncryptPassword(string password, string dbName)
        {
            if (string.IsNullOrEmpty(password))
                return string.Empty;

            try
            {
                // Convert the password to bytes
                byte[] passwordBytes = Encoding.UTF8.GetBytes(password);

                // Use database name as entropy
                byte[] entropyBytes = Encoding.UTF8.GetBytes(dbName);

                // Encrypt the password using DPAPI (Windows Data Protection API)
                byte[] encryptedBytes = ProtectedData.Protect(
                    passwordBytes,
                    entropyBytes, // Use DB name as entropy
                    DataProtectionScope.CurrentUser); // Scope: only current Windows user can decrypt

                // Convert to Base64 for storage
                return Convert.ToBase64String(encryptedBytes);
            }
            catch (Exception ex)
            {
                throw new Exception("Failed to encrypt password", ex);
            }
        }

        /// <summary>
        /// Decrypts a password using Windows Data Protection API with database name as entropy
        /// </summary>
        /// <param name="encryptedPassword">Base64 encoded encrypted password</param>
        /// <param name="dbName">Database name used as entropy during encryption</param>
        /// <returns>The decrypted password</returns>
        private string DecryptPassword(string encryptedPassword, string dbName)
        {
            if (string.IsNullOrEmpty(encryptedPassword))
                return string.Empty;

            try
            {
                // Convert from Base64
                byte[] encryptedBytes = Convert.FromBase64String(encryptedPassword);

                // Use same database name as entropy
                byte[] entropyBytes = Encoding.UTF8.GetBytes(dbName);

                // Decrypt the password using DPAPI
                byte[] decryptedBytes = ProtectedData.Unprotect(
                    encryptedBytes,
                    entropyBytes, // Use same database name as entropy
                    DataProtectionScope.CurrentUser); // Same scope used for encryption

                // Convert back to string
                return Encoding.UTF8.GetString(decryptedBytes);
            }
            catch (Exception ex)
            {
                throw new Exception("Failed to decrypt password", ex);
            }
        }

        #endregion
    }
}
