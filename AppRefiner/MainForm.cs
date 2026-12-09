using AppRefiner.Commands;
using AppRefiner.Commands.BuiltIn;
using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.Database.SqlProxy;
using AppRefiner.Dialogs;
using AppRefiner.Events;
using AppRefiner.LanguageExtensions;
using AppRefiner.LiveProject.Recovery;
using AppRefiner.Linters;
using AppRefiner.Plugins;
using AppRefiner.Properties;
using AppRefiner.Refactors;
using AppRefiner.Refactors.Hidden;
using AppRefiner.Services;
using AppRefiner.Snapshots;
using AppRefiner.Stylers;
using AppRefiner.Templates;
using AppRefiner.TooltipProviders;
using DiffPlex.Model;
using Microsoft.Win32;
using PeopleCodeParser.SelfHosted;
using PeopleCodeParser.SelfHosted.Lexing;
using PeopleCodeParser.SelfHosted.Nodes;
using PeopleCodeParser.SelfHosted.Visitors;
using PeopleCodeParser.SelfHosted.Visitors.Models;
using PeopleCodeTypeInfo.Functions;
using PeopleCodeTypeInfo.Inference;
using PeopleCodeTypeInfo.Types;
using SQL.Formatter;
using SQL.Formatter.Core;
using SQL.Formatter.Language;
using SqlParser;
using System.Data;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Xml;
using static AppRefiner.AutoCompleteService;
using static AppRefiner.ScintillaEditor;

namespace AppRefiner
{
    public partial class MainForm : Form
    {
        // P/Invoke declarations for sending keystrokes to App Designer
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, int dwFlags, int dwExtraInfo);

        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int VK_CONTROL = 0x11;
        private const int VK_O = 0x4F;

        // Services for handling OS-level interactions
        private WinEventService? winEventService;
        private ApplicationKeyboardService? applicationKeyboardService;
        private DialogCenteringService? dialogCenteringService;
        private StackTraceNavigatorDialog? stackTraceNavigatorDialog;

        // HashSet to track process IDs that already have AppDesignerProcess objects created
        private readonly HashSet<uint> trackedProcessIds = new();
        private LinterManager? linterManager; // Added LinterManager
        private StylerManager? stylerManager; // Added StylerManager
        private AutoCompleteService? autoCompleteService; // Added AutoCompleteService
        private RefactorManager? refactorManager; // Added RefactorManager
        private SettingsService? settingsService; // Added SettingsService
        private FunctionCacheManager? functionCacheManager;

        /// <summary>
        /// Static access to the function cache for quick-fix resolvers. The cache is local
        /// SQLite keyed by DBName — usable without a live database connection.
        /// </summary>
        public static FunctionCacheManager? FunctionCache { get; private set; }
        private CommandManager? commandManager; // Added CommandManager for plugin commands
        private TypeExtensionManager? languageExtensionManager; // Added LanguageExtensionManager
        private AutoSuggestSettings autoSuggestSettings = AutoSuggestSettings.GetDefault(); // Auto suggest configuration 
        private ScintillaEditor? activeEditor = null;
        private AppDesignerProcess? activeAppDesigner = null;
        private Dictionary<uint, AppDesignerProcess> AppDesignerProcesses = [];
        private readonly ProjectRecoveryService projectRecovery = new(
            Settings.Default.ProjectRecoveryEnabled, Settings.Default.ProjectRecoveryRetentionDays);

        /// <summary>Project recovery, for commands that recover on request.</summary>
        internal ProjectRecoveryService ProjectRecovery => projectRecovery;
        private Dictionary<string, (int FirstLine, int CursorPosition)> lastKnownPositions = new();

        // Current shortcut flags state - tracks which shortcuts are enabled
        private EventHookInstaller.ShortcutType currentShortcutFlags = EventHookInstaller.ShortcutType.All;

        // Flag to track if autocomplete conflict warning has been shown this session
        private bool hasShownAutocompleteConflictWarning = false;

        /// <summary>
        /// Gets the currently active editor
        /// </summary>
        public ScintillaEditor? ActiveEditor => activeEditor;
        /// <summary>
        /// Gets the currently active AppDesigner process
        /// </summary>
        public AppDesignerProcess? ActiveAppDesigner => activeAppDesigner;
        /// <summary>
        /// Gets the language extension manager
        /// </summary>
        public TypeExtensionManager? TypeExtensionManager => languageExtensionManager;

        private List<BaseTooltipProvider> tooltipProviders = new();

        // Static list of available commands
        public static List<Command> AvailableCommands = new();

        // Path for linting report output
        private string? lintReportPath;
        private string? TNS_ADMIN;
        private const int WM_SCN_EVENT_MASK = 0x7000;
        private const int SCN_DWELLSTART = 2016;
        private const int SCN_DWELLEND = 2017;
        private const int SCN_SAVEPOINTREACHED = 2002;
        private const int AR_APP_PACKAGE_SUGGEST = 2500; // New constant for app package suggest
        private const int AR_CREATE_SHORTHAND = 2501; // New constant for create shorthand detection
        private const int AR_TYPING_PAUSE = 2502; // New constant for typing pause detection
        private const int AR_BEFORE_DELETE_ALL = 2503; // New constant for before delete all detection
        private const int AR_FOLD_MARGIN_CLICK = 2504;
        private const int AR_CONCAT_SHORTHAND = 2505; // New constant for concat shorthand detection
        private const int AR_INSERT_CHECK = 2506; // New constant for text insert check (can change the text with SC_CHANGEINSERTION)
        
        private const int AR_KEY_COMBINATION = 2507; // New constant for key combination detection
        private const int AR_MSGBOX_SHORTHAND = 2508;
        private const int AR_VARIABLE_SUGGEST = 2509; // New constant for variable auto suggest when & is typed
        private const int AR_CURSOR_POSITION_CHANGED = 2510; // New constant for cursor position change detection
        public const int AR_FUNCTION_CALL_TIP = 2511; // Function call tip notification for '(', ')', and ',' characters
        private const int AR_OBJECT_MEMBERS = 2512; // Object member suggestions when '.' is typed
        private const int AR_SYSTEM_VARIABLE_SUGGEST = 2513; // System variable suggestions when '%' is typed
        private const int AR_SCINTILLA_ALREADY_LOADED = 2514; // Scintilla DLL is already loaded
        private const int AR_SCINTILLA_LOAD_SUCCESS = 2515; // Scintilla DLL loaded successfully
        private const int AR_SCINTILLA_LOAD_FAILED = 2516; // Scintilla DLL load failed (wParam contains GetLastError)
        private const int AR_SCINTILLA_IN_USE = 2517; // Scintilla DLL in use (active windows exist, cannot replace)
        private const int AR_SCINTILLA_NOT_FOUND = 2518; // Scintilla DLL file not found at specified path (wParam=(major<<16)|minor, lParam=(build<<16)|revision)
        private const int AR_CONTEXT_MENU_OPTION = 2520; // Context menu option selected (wParam=option ID, lParam=toggle state for checkboxes or 0)
        private const int AR_DOC_MODIFIED = 2521; // Document text changed (posted; wParam=PACK(hwnd, 0)) - invalidates content caches
        private const int AR_SUBCLASS_ACK = 2522; // Subclass request result (wParam=PACK(scintillaHwnd, SubclassAckFlags), lParam=parentHwnd)
        private const int AR_EDITOR_DESTROYED = 2523; // Subclassed editor received WM_NCDESTROY (posted; wParam=PACK(hwnd, 0)) - evicts tracked editor state
        private const int AR_PROJECT_CHANGED = 2527; // Open project changed (posted, coalesced; wParam=modified flag, lParam=App Designer main window)
        private const int AR_APP_CLOSED = 2528; // App Designer's main window is being destroyed: a normal close (posted; wParam=process id, lParam=main window)
        private const int AR_FUNCTION_SUGGEST = 2524; // Function name suggestions (Ctrl+Space on a plain identifier; C#-only, no hook producer)
        private const int AR_DEFINITION_SUGGEST = 2525; // Definition name suggestions after <keyword>.<ident> (wParam=position, lParam=PACK(hwnd, 0))
        private const int AR_ANNOTATION_SUGGEST = 2526; // Annotation type suggestions inside "/* as " (wParam=position, lParam=PACK(hwnd, 0))
        private const int AR_SUBCLASS_RESULTS_LIST = 1007; // Message to subclass Results list view
        private const int AR_SET_OPEN_TARGET = 1008; // Message to set open target for Results list interception

        // Context menu option IDs
        private const int IDM_COMMAND_PALETTE = 1001;
        private const int IDM_MINIMAP = 1002;
        private const int IDM_PARAM_NAMES = 1003;
        private const int SCN_USERLISTSELECTION = 2014; // User list selection notification
        private const int SCN_CALLTIPCLICK = 2021;
        private const int SCN_AUTOCSELECTION = 2022; // Autocompletion selection notification
        private const int SCN_AUTOCCOMPLETED = 2030; // Autocompletion completed notification
        private const int SCI_REPLACESEL = 0x2170; // Constant for SCI_REPLACESEL

        private bool isLoadingSettings = false;

        // Add a private field for the SnapshotManager
        private SnapshotManager? snapshotManager;

        // Fields for editor management
        private Dictionary<ScintillaEditor, DateTime> lastStylerProcessingTime = new();
        private const int STYLER_PROCESSING_DEBOUNCE_MS = 1000; // Prevent duplicate processing within 100ms

        // Throttling for duplicate shortcut prevention
        private DateTime _lastShortcutTime = DateTime.MinValue;
        private const int SHORTCUT_THROTTLE_MS = 300; // Very short window to catch rapid duplicates

        // Fields for debouncing SAVEPOINTREACHED events
        private readonly object savepointLock = new();
        private DateTime lastSavepointTime = DateTime.MinValue;
        private System.Threading.Timer? savepointDebounceTimer = null;
        private ScintillaEditor? pendingSaveEditor = null;
        private const int SAVEPOINT_DEBOUNCE_MS = 300;

        // Fields for debouncing window focus events
        private readonly object focusEventLock = new();
        private System.Threading.Timer? focusDebounceTimer = null;
        private IntPtr pendingFocusHwnd = IntPtr.Zero;
        private const int FOCUS_DEBOUNCE_MS = 150;

        // Fields for Application Designer validation retry mechanism
        private readonly object validationRetryLock = new();
        private readonly Dictionary<uint, System.Threading.Timer> validationRetryTimers = new();
        private readonly Dictionary<uint, int> validationRetryAttempts = new();
        private readonly Dictionary<uint, IntPtr> validationRetryHandles = new();
        private const int VALIDATION_RETRY_BASE_DELAY_MS = 250; // Start with 250ms
        private const int VALIDATION_RETRY_MAX_ATTEMPTS = 10; // Try up to 10 times
        private const int VALIDATION_RETRY_MAX_DELAY_MS = 3000; // Cap at 2 seconds

        // Add instance of the new TemplateManager
        private TemplateManager templateManager = new();

        // Dictionary to keep track of generated UI controls for template parameters
        private Dictionary<string, Control> currentTemplateInputControls = new();

        // Flag to indicate if What's New dialog should be shown
        private readonly bool shouldShowWhatsNew;

        public MainForm(bool shouldShowWhatsNew = false)
        {
            this.shouldShowWhatsNew = shouldShowWhatsNew;
            InitializeComponent();

        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            AppDesignerProcess.CallbackWindow = this.Handle;

            isLoadingSettings = true; // Prevent immediate saves during initial load

            // Instantiate and start services
            settingsService = new SettingsService(); // Instantiate SettingsService first
            dialogCenteringService = new DialogCenteringService(settingsService);
            applicationKeyboardService = new ApplicationKeyboardService();

            // Hooks must always be installed from this (persistent) thread — see
            // EventHookInstaller.HookInstallContext
            EventHookInstaller.HookInstallContext = SynchronizationContext.Current;

            winEventService = new WinEventService();
            winEventService.WindowFocused += HandleWindowFocusEvent;
            winEventService.WindowCreated += HandleScintillaWindowCreated;
            winEventService.WindowShown += HandleWindowShownEvent;
            winEventService.WindowDestroyed += HandleWindowDestroyedEvent;
            winEventService.Start();

            // Instantiate LinterManager (passing UI elements)
            // LoadGeneralSettings needs lintReportPath BEFORE LinterManager is created
            var generalSettings = settingsService.LoadGeneralSettings();
            chkCodeFolding.Checked = generalSettings.CodeFolding;
            chkInitCollapsed.Checked = generalSettings.InitCollapsed;
            chkOnlyPPC.Checked = generalSettings.OnlyPPC;
            chkBetterSQL.Checked = generalSettings.BetterSQL;
            chkAutoDark.Checked = generalSettings.AutoDark;
            chkAutoPairing.Checked = generalSettings.AutoPair; // Assuming chkAutoPairing corresponds to AutoPair
            chkPromptForDB.Checked = generalSettings.PromptForDB;
            chkProjectRecovery.Checked = Settings.Default.ProjectRecoveryEnabled;
            LoadCodeAssistSettings();
            LoadProjectSyncSettings();
            numProjectRecoveryDays.Value = Math.Clamp(Settings.Default.ProjectRecoveryRetentionDays,
                (int)numProjectRecoveryDays.Minimum, (int)numProjectRecoveryDays.Maximum);
            lintReportPath = generalSettings.LintReportPath;
            TNS_ADMIN = generalSettings.TNS_ADMIN;
            chkEventMapping.Checked = generalSettings.CheckEventMapping;
            chkEventMapXrefs.Checked = generalSettings.CheckEventMapXrefs;
            optClassPath.Checked = generalSettings.ShowClassPath;
            optClassText.Checked = generalSettings.ShowClassText;
            chkRememberFolds.Checked = generalSettings.RememberFolds;
            chkOverrideFindReplace.Checked = generalSettings.OverrideFindReplace;
            chkAutoCenterDialogs.Checked = generalSettings.AutoCenterDialogs;
            chkMultiSelection.Checked = generalSettings.MultiSelection;
            chkOverrideOpen.Checked = generalSettings.OverrideOpen;
            chkLineSelectionFix.Checked = generalSettings.LineSelectionFix;
            chkInlineParameterHints.Checked = generalSettings.ShowParamNames;
            chkDocMinimap.Checked = generalSettings.MiniMapOpen;
            chkShowStatementNumbers.Checked = generalSettings.ShowStatementNumbers;
            chkUseEnhancedEditor.Checked = generalSettings.UseEnhancedEditor;
            chkInlineParameterHints.Enabled = chkUseEnhancedEditor.Checked;
            txtLintReportDir.Text = generalSettings.LintReportPath;
            txtTnsAdminDir.Text = generalSettings.TNS_ADMIN;

            // Initialize theme combo box with all available themes
            cmbTheme.Items.Clear();
            foreach (var theme in Enum.GetNames(typeof(Theme)))
            {
                cmbTheme.Items.Add(theme);
            }

            // Load theme settings
            if (Enum.TryParse<Theme>(generalSettings.Theme, out var selectedTheme))
            {
                cmbTheme.SelectedItem = selectedTheme.ToString();
            }
            else
            {
                cmbTheme.SelectedItem = Theme.Default.ToString();
            }

            chkFilled.Checked = generalSettings.ThemeFilled;

            // Load AutoSuggest settings
            autoSuggestSettings = settingsService.LoadAutoSuggestSettings();
            chkVariableSuggestions.Checked = autoSuggestSettings.VariableSuggestions;
            chkFunctionSignatures.Checked = autoSuggestSettings.FunctionSignatures;
            chkObjectMembers.Checked = autoSuggestSettings.ObjectMembers;
            chkSystemVariables.Checked = autoSuggestSettings.SystemVariables;

            linterManager = new LinterManager(this, dataGridView1, lintReportPath, settingsService);
            linterManager.InitializeLinterOptions(); // Initialize linters via the manager
            dataGridView1.CellPainting += dataGridView1_CellPainting; // Wire up CellPainting

            // Instantiate StylerManager (passing UI elements)
            stylerManager = new StylerManager(this, dataGridView3, settingsService);
            stylerManager.InitializeStylerOptions(); // Initialize stylers via the manager

            // Instantiate AutoCompleteService
            autoCompleteService = new AutoCompleteService(this);

            // Instantiate RefactorManager
            refactorManager = new RefactorManager(this, gridRefactors);
            refactorManager.InitializeRefactorOptions(); // Initialize refactors via the manager

            // Instantiate CommandManager and discover plugin commands
            commandManager = new CommandManager();
            commandManager.DiscoverAndCacheCommands();

            // Instantiate LanguageExtensionManager
            languageExtensionManager = new TypeExtensionManager(this, gridExtensions, settingsService);
            languageExtensionManager.InitializeLanguageExtensions();

            // Set extension manager references
            TooltipManager.ExtensionManager = languageExtensionManager;
            AutoCompleteService.ExtensionManager = languageExtensionManager;

            // Load templates using the manager and populate ComboBox
            templateManager.LoadTemplates();
            cmbTemplates.Items.Clear();
            templateManager.LoadedTemplates.ForEach(t => cmbTemplates.Items.Add(t));
            if (cmbTemplates.Items.Count > 0)
            {
                cmbTemplates.SelectedIndex = 0;
                // Trigger selection change to initialize UI
                CmbTemplates_SelectedIndexChanged(cmbTemplates, EventArgs.Empty);
            }
            cmbTemplates.SelectedIndexChanged += CmbTemplates_SelectedIndexChanged;

            // Wire up keyboard service with context factory so shortcuts get proper context
            applicationKeyboardService?.SetCommandContextFactory(CreateCommandContext);

            // Initialize shortcuts for plugin commands (after context factory setup)
            if (applicationKeyboardService != null)
            {
                commandManager?.InitializeCommandShortcuts(applicationKeyboardService);
            }
            RefreshCommandSurfaces();

            // Initialize the tooltip providers
            TooltipManager.Initialize();
            InitTooltipOptions(); // Needs to run before LoadTooltipStates

            // Load Tooltip states using the service
            settingsService.LoadTooltipStates(tooltipProviders, dataGridViewTooltips);

            // Register keyboard shortcuts for Command Palette (keep this one as it's core functionality)
            applicationKeyboardService?.RegisterShortcut("CommandPalette", AppRefiner.ModifierKeys.Control | AppRefiner.ModifierKeys.Shift, Keys.P, ShowCommandPalette);

            // Note: Better Find still uses special handlers for Ctrl+F and Ctrl+H as they have custom behavior
            applicationKeyboardService?.RegisterShortcut("BetterFind", AppRefiner.ModifierKeys.Control, Keys.F, showBetterFindHandler); // Ctrl + F
            applicationKeyboardService?.RegisterShortcut("BetterFindReplace", AppRefiner.ModifierKeys.Control, Keys.H, showBetterFindReplaceHandler); // Ctrl + H

            // Register refactor shortcuts (refactors use dynamic command generation, not BaseCommand classes)
            RegisterRefactorShortcuts();

            // All other shortcuts are now registered through built-in BaseCommand classes via CommandManager


            // Initialize snapshot manager
            snapshotManager = SnapshotManager.CreateFromSettings();

            // Instantiate FunctionCacheManager
            FunctionCache = functionCacheManager = FunctionCacheManager.CreateFromSettings();

            // Attach event handlers for immediate save
            AttachEventHandlersForImmediateSave();

            // Initialize shortcut flags based on current settings
            InitializeShortcutFlags();

            isLoadingSettings = false; // Allow immediate saves now

            // Show/hide What's New link based on file existence and assembly version
            UpdateWhatsNewLinkVisibility();

            /* Scan for existing App Designer processes */
            foreach (var proc in Process.GetProcessesByName("pside"))
            {
                ValidateAndCreateAppDesignerProcess((uint)proc.Id, proc.MainWindowHandle);
                //AppDesignerProcess adp = new AppDesignerProcess((uint)proc.Id, resultsList, GetGeneralSettingsObject());
                //AppDesignerProcesses.Add((uint)proc.Id, adp);
            }

            /* Check for new version */
            bool newVersionAvailable = IsNewVersionAvailable();
            this.Height -= splitContainer1.Panel2.Height;
            splitContainer1.Panel2Collapsed = !newVersionAvailable;

        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            if (shouldShowWhatsNew)
            {
                ShowWhatsNewDialog();
            }

            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            var currentVersion = assembly.GetName().Version;
            Text += currentVersion != null ? $" - v{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}" : string.Empty;

            // Check for autocomplete conflicts on startup
            CheckAutocompleteConflict();
        }

        private void UpdateWhatsNewLinkVisibility()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var version = assembly.GetName().Version?.ToString();

                // Check if whats-new.txt exists
                var whatsNewPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "whats-new.txt");

                // Hide link if version is null or file doesn't exist
                if (version == null || !File.Exists(whatsNewPath))
                {
                    lnkWhatsNew.Visible = false;
                    Debug.Log($"What's New link hidden: version={version ?? "null"}, file exists={File.Exists(whatsNewPath)}");
                }
                else
                {
                    lnkWhatsNew.Visible = true;
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error updating What's New link visibility: {ex.Message}");
                lnkWhatsNew.Visible = false; // Hide on error
            }
        }

        private void ShowWhatsNewDialog()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();

                var currentVersion = assembly.GetName().Version;
                var version = currentVersion != null ? $" - v{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Build}" : string.Empty;
                // Don't show dialog if version is null
                if (version == null)
                {
                    Debug.Log("Cannot show What's New dialog: Assembly version is null");
                    return;
                }

                // Check if whats-new.txt exists before creating dialog
                var whatsNewPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "whats-new.txt");
                if (!File.Exists(whatsNewPath))
                {
                    Debug.Log($"Cannot show What's New dialog: whats-new.txt not found at {whatsNewPath}");
                    return;
                }

                var whatsNewDialog = new WhatsNewDialog(version, this.Handle);
                var result = whatsNewDialog.ShowDialog(new WindowWrapper(this.Handle));

                // If user checked "Don't show again", save the preference
                if (whatsNewDialog.DontShowAgain)
                {
                    Properties.Settings.Default.ShowWhatsNewDialog = false;
                    Properties.Settings.Default.Save();
                    Debug.Log("User disabled What's New dialog");
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error showing What's New dialog: {ex.Message}");
                // Silently fail - don't show dialog if any error occurs
            }
        }

        private bool IsNewVersionAvailable()
        {
            try
            {
                // Get current assembly version
                var currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                if (currentVersion == null)
                {
                    Debug.Log("IsNewVersionAvailable: Current assembly version is null");
                    return false;
                }

                // Fetch latest release from GitHub API
                using var client = new HttpClient();
                client.DefaultRequestHeaders.Add("User-Agent", "AppRefiner");
                client.Timeout = TimeSpan.FromSeconds(5); // 5 second timeout to avoid hanging

                var response = Task.Run(async () =>
                    await client.GetAsync("https://api.github.com/repos/Gideon-Taylor/AppRefiner/releases?per_page=1&page=1")
                ).Result;

                if (!response.IsSuccessStatusCode)
                {
                    Debug.Log($"IsNewVersionAvailable: GitHub API request failed with status {response.StatusCode}");
                    return false;
                }

                var json = Task.Run(async () => await response.Content.ReadAsStringAsync()).Result;

                // Parse JSON array
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                {
                    Debug.Log("IsNewVersionAvailable: No releases found");
                    return false;
                }

                // Get first release (most recent)
                var latestRelease = root[0];

                if (!latestRelease.TryGetProperty("tag_name", out var tagNameElement))
                {
                    Debug.Log("IsNewVersionAvailable: tag_name property not found");
                    return false;
                }

                var tagName = tagNameElement.GetString();
                if (string.IsNullOrEmpty(tagName))
                {
                    Debug.Log("IsNewVersionAvailable: tag_name is null or empty");
                    return false;
                }

                // Remove 'v' prefix if present (e.g., "v1.2.3.4" -> "1.2.3.4")
                if (tagName.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                {
                    tagName = tagName.Substring(1);
                }

                // Parse as Version
                if (!Version.TryParse(tagName, out var latestVersion))
                {
                    Debug.Log($"IsNewVersionAvailable: Could not parse tag_name '{tagName}' as Version");
                    return false;
                }

                // Compare versions
                var isNewer = latestVersion > currentVersion;
                Debug.Log($"IsNewVersionAvailable: Current version {currentVersion}, Latest version {latestVersion}, Newer: {isNewer}");

                return isNewer;
            }
            catch (Exception ex)
            {
                Debug.Log($"IsNewVersionAvailable: Exception occurred: {ex.Message}");
                return false;
            }
        }

        private void AttachEventHandlersForImmediateSave()
        {
            chkCodeFolding.CheckedChanged += GeneralSetting_Changed;
            chkInitCollapsed.CheckedChanged += GeneralSetting_Changed;
            chkOnlyPPC.CheckedChanged += GeneralSetting_Changed;
            chkBetterSQL.CheckedChanged += GeneralSetting_Changed;
            chkAutoDark.CheckedChanged += GeneralSetting_Changed;
            chkAutoPairing.CheckedChanged += GeneralSetting_Changed;
            chkPromptForDB.CheckedChanged += GeneralSetting_Changed;
            chkProjectRecovery.CheckedChanged += ProjectRecovery_CheckedChanged;
            numProjectRecoveryDays.ValueChanged += ProjectRecoveryDays_ValueChanged;
            cboCodeAssistAgent.SelectedIndexChanged += CodeAssistAgent_SelectedIndexChanged;
            txtCodeAssistCommand.Leave += CodeAssistCommand_Leave;
            chkCodeAssistReferences.CheckedChanged += CodeAssistReferences_CheckedChanged;
            chkCodeAssistMcp.CheckedChanged += CodeAssistMcp_CheckedChanged;
            txtProjectSyncFolder.Leave += ProjectSyncFolder_Leave;
            btnProjectSyncBrowse.Click += ProjectSyncBrowse_Click;
            txtProjectSyncPrefix.Leave += ProjectSyncPrefix_Leave;
            chkProjectSyncPeopleTools.CheckedChanged += ProjectSyncPeopleTools_CheckedChanged;
            // The sync folder can also be chosen when a sync first needs one; show it here when that happens.
            Settings.Default.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(Settings.Default.ProjectSyncDirectory) && !IsDisposed && IsHandleCreated)
                    BeginInvoke(() => { if (!txtProjectSyncFolder.Focused) txtProjectSyncFolder.Text = Settings.Default.ProjectSyncDirectory; });
            };
            chkEventMapping.CheckedChanged += GeneralSetting_Changed;
            chkEventMapXrefs.CheckedChanged += GeneralSetting_Changed;
            optClassPath.CheckedChanged += GeneralSetting_Changed;
            optClassText.CheckedChanged += GeneralSetting_Changed;
            chkRememberFolds.CheckedChanged += GeneralSetting_Changed;
            chkOverrideFindReplace.CheckedChanged += GeneralSetting_Changed;
            chkOverrideOpen.CheckedChanged += GeneralSetting_Changed;
            chkAutoCenterDialogs.CheckedChanged += GeneralSetting_Changed;
            chkMultiSelection.CheckedChanged += GeneralSetting_Changed;
            chkLineSelectionFix.CheckedChanged += GeneralSetting_Changed;
            chkInlineParameterHints.CheckedChanged += GeneralSetting_Changed;
            chkDocMinimap.CheckedChanged += GeneralSetting_Changed;
            chkShowStatementNumbers.CheckedChanged += GeneralSetting_Changed;
            chkUseEnhancedEditor.CheckedChanged += GeneralSetting_Changed;

            // Theme controls
            cmbTheme.SelectedIndexChanged += ThemeSetting_Changed;
            chkFilled.CheckedChanged += ThemeSetting_Changed;

            // AutoSuggest checkboxes
            chkVariableSuggestions.CheckedChanged += AutoSuggestSetting_Changed;
            chkFunctionSignatures.CheckedChanged += AutoSuggestSetting_Changed;
            chkObjectMembers.CheckedChanged += AutoSuggestSetting_Changed;
            chkSystemVariables.CheckedChanged += AutoSuggestSetting_Changed;

            // DataGridViews CellValueChanged events will also call SaveSettings
        }

        private void GeneralSetting_Changed(object? sender, EventArgs e)
        {
            if (isLoadingSettings) return;

            // Enhanced editor disclaimer — only when toggling ON
            if (sender == chkUseEnhancedEditor)
            {
                if (chkUseEnhancedEditor.Checked)
                {
                    var disclaimer = new EnhancedEditorDisclaimerDialog(this.Handle);
                    var result = disclaimer.ShowDialog(new WindowWrapper(this.Handle));

                    if (result == DialogResult.OK)
                    {
                        chkInlineParameterHints.Enabled = true;
                    }
                    else
                    {
                        // User declined — revert without re-triggering this handler
                        isLoadingSettings = true;
                        chkUseEnhancedEditor.Checked = false;
                        chkInlineParameterHints.Checked = false;
                        chkInlineParameterHints.Enabled = false;
                        isLoadingSettings = false;
                        SaveSettings();
                        return;
                    }
                }
                else
                {
                    // Enhanced editor unchecked directly — disable parameter hints
                    isLoadingSettings = true;
                    chkInlineParameterHints.Checked = false;
                    chkInlineParameterHints.Enabled = false;
                    isLoadingSettings = false;
                }
            }

            // Check if this is a shortcut-related checkbox change
            if (sender == chkOverrideOpen || sender == chkOverrideFindReplace || sender == chkLineSelectionFix)
            {
                UpdateShortcutFlags();
            }
            if (sender == chkOverrideOpen)
            {
                btnConfigSmartOpen.Enabled = chkOverrideOpen.Checked;
            }

            // Statement-number margin: apply/restore immediately on the active editor so the
            // toggle takes effect at once instead of waiting for the next content-change reparse.
            // Both calls self-guard (Apply no-ops on a null/non-PeopleCode program, Restore no-ops
            // when the margin was never repurposed), and other open editors self-heal on their
            // next CheckForContentChanges pass.
            if (sender == chkShowStatementNumbers && activeEditor != null)
            {
                if (chkShowStatementNumbers.Checked)
                {
                    ScintillaManager.ApplyStatementNumberMargin(activeEditor, activeEditor.GetParsedProgram());
                }
                else if (activeEditor.StatementNumberMarginIndex >= 0)
                {
                    ScintillaManager.RestoreLineNumberMargin(activeEditor);
                }
            }

            SaveSettings(); // Call the consolidated SaveSettings method
        }

        private void AutoSuggestSetting_Changed(object? sender, EventArgs e)
        {
            if (isLoadingSettings) return;

            // Update the in-memory settings object
            autoSuggestSettings.VariableSuggestions = chkVariableSuggestions.Checked;
            autoSuggestSettings.FunctionSignatures = chkFunctionSignatures.Checked;
            autoSuggestSettings.ObjectMembers = chkObjectMembers.Checked;
            autoSuggestSettings.SystemVariables = chkSystemVariables.Checked;

            // Save to settings service
            settingsService?.SaveAutoSuggestSettings(autoSuggestSettings);
            settingsService?.SaveChanges();

            // Check for autocomplete conflicts after settings change
            CheckAutocompleteConflict();
        }

        /// <summary>
        /// Checks if any AppRefiner autocomplete features are enabled
        /// </summary>
        private bool IsAppRefinerAutocompleteEnabled()
        {
            return autoSuggestSettings.VariableSuggestions ||
                   autoSuggestSettings.FunctionSignatures ||
                   autoSuggestSettings.ObjectMembers ||
                   autoSuggestSettings.SystemVariables;
        }

        /// <summary>
        /// Checks if Application Designer's delivered AutoSuggest feature is enabled via registry
        /// </summary>
        private bool IsApplicationDesignerAutocompleteEnabled()
        {
            try
            {
                // PeopleSoft Application Designer stores settings in:
                // HKEY_CURRENT_USER\Software\PeopleSoft\Application Designer\Settings
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\PeopleSoft\PeopleTools\Release8.40\PSIDE"))
                {
                    if (key != null)
                    {
                        // The setting name is "EnableAutoCompletion" - it's a DWORD value
                        // 1 = enabled, 0 = disabled
                        object? value = key.GetValue("EnableAutoCompletion");
                        if (value != null && value is int intValue)
                        {
                            return intValue == 1;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error checking Application Designer AutoSuggest registry setting");
            }

            // If we can't read the registry or the key doesn't exist, assume it's not enabled
            return false;
        }

        /// <summary>
        /// Checks for conflicts between AppRefiner and Application Designer autocomplete features
        /// and displays a warning dialog if both are enabled (only once per session)
        /// </summary>
        private void CheckAutocompleteConflict()
        {
            // Only check if AppRefiner autocomplete is enabled
            if (!IsAppRefinerAutocompleteEnabled())
            {
                return;
            }

            // Check if Application Designer's autocomplete is also enabled
            if (IsApplicationDesignerAutocompleteEnabled())
            {
                // Only show the warning once per session
                if (hasShownAutocompleteConflictWarning)
                {
                    return;
                }

                // Mark that we've shown the warning for this session
                hasShownAutocompleteConflictWarning = true;

                // Show warning dialog
                Task.Delay(100).ContinueWith(_ =>
                {
                    try
                    {
                        string message = "AppRefiner has detected that both AppRefiner's Auto Suggest feature and " +
                                       "Application Designer's delivered AutoSuggest feature are currently enabled.\n\n" +
                                       "These two features conflict with each other and can cause unexpected behavior. " +
                                       "We highly recommend disabling one of them.\n\n" +
                                       "To disable Application Designer's AutoSuggest:\n" +
                                       "1. In Application Designer, go to Tools → Options...\n" +
                                       "2. Click the Editor tab\n" +
                                       "3. Uncheck 'Enable AutoSuggest'\n" +
                                       "4. Click OK\n\n" +
                                       "Alternatively, you can disable AppRefiner's Auto Suggest features in the Settings tab.";

                        var mainHandle = IntPtr.Zero;
                        if (activeAppDesigner != null)
                        {
                            var process = Process.GetProcessById((int)activeAppDesigner.ProcessId);
                            mainHandle = process.MainWindowHandle;
                        }

                        if (mainHandle != IntPtr.Zero)
                        {
                            var handleWrapper = new WindowWrapper(mainHandle);
                            new MessageBoxDialog(
                                message,
                                "AutoComplete Feature Conflict Detected",
                                MessageBoxButtons.OK,
                                mainHandle
                            ).ShowDialog(handleWrapper);
                        }
                        else
                        {
                            // Fallback to showing on the MainForm if no active app designer
                            this.Invoke(() =>
                            {
                                new MessageBoxDialog(
                                    message,
                                    "AutoComplete Feature Conflict Detected",
                                    MessageBoxButtons.OK,
                                    this.Handle
                                ).ShowDialog(new WindowWrapper(this.Handle));
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogException(ex, "Error showing autocomplete conflict dialog");
                    }
                });
            }
        }

        /// <summary>
        /// Handles changes to theme-related settings (combo box or checkbox)
        /// </summary>
        private void ThemeSetting_Changed(object? sender, EventArgs e)
        {
            if (isLoadingSettings) return;
            if (cmbTheme.SelectedItem == null) return;

            // Parse the selected theme
            if (!Enum.TryParse<Theme>(cmbTheme.SelectedItem.ToString(), out var selectedTheme))
            {
                Debug.Log("Invalid theme selected");
                return;
            }

            // Determine the theme style based on checkbox
            var themeStyle = chkFilled.Checked ? ThemeStyle.Filled : ThemeStyle.Outline;

            Debug.Log($"Applying theme: {selectedTheme} with style: {themeStyle}");

            // Apply the theme to all known AppDesigner processes
            foreach (var appDesigner in AppDesignerProcesses.Values)
            {
                try
                {
                    bool success = ThemeManager.ApplyTheme(appDesigner, selectedTheme, themeStyle);
                    if (success)
                    {
                        Debug.Log($"Successfully applied theme to process {appDesigner.ProcessId}");
                    }
                    else
                    {
                        Debug.Log($"Failed to fully apply theme to process {appDesigner.ProcessId}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"Error applying theme to process {appDesigner.ProcessId}");
                }
            }

            // Save the settings
            SaveSettings();
        }

        /// <summary>
        /// Applies the current theme settings to a newly created AppDesigner process
        /// </summary>
        /// <param name="process">The AppDesigner process to apply the theme to</param>
        private void ApplyCurrentThemeToProcess(AppDesignerProcess process)
        {
            if (process == null || cmbTheme.SelectedItem == null) return;

            if (Enum.TryParse<Theme>(cmbTheme.SelectedItem.ToString(), out var theme))
            {
                var style = chkFilled.Checked ? ThemeStyle.Filled : ThemeStyle.Outline;
                try
                {
                    ThemeManager.ApplyTheme(process, theme, style);
                    Debug.Log($"Applied theme {theme} ({style}) to new process {process.ProcessId}");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"Failed to apply theme to process {process.ProcessId}");
                }
            }
        }

        private void UpdateShortcutFlags()
        {
            // Start with Command Palette and LineSelection always enabled? Wait, no, LineSelection is optional
            // From original: CommandPalette and LineExtend always? But now LineSelection is toggleable
            // Original had LineExtend always, but now it's toggleable, so remove always
            currentShortcutFlags = EventHookInstaller.ShortcutType.CommandPalette;

            // Add Open shortcut if checkbox is checked
            if (chkOverrideOpen.Checked)
            {
                currentShortcutFlags |= EventHookInstaller.ShortcutType.Open;
            }

            // Add Search shortcut if checkbox is checked
            if (chkOverrideFindReplace.Checked)
            {
                currentShortcutFlags |= EventHookInstaller.ShortcutType.Search;
            }

            // Add Line Selection shortcut if checkbox is checked
            if (chkLineSelectionFix.Checked)
            {
                currentShortcutFlags |= EventHookInstaller.ShortcutType.LineSelection;
            }

            // Notify all processes of the change
            NotifyMainWindowShortcutsChange(currentShortcutFlags);
        }

        private void InitializeShortcutFlags()
        {
            // Start with Command Palette only, since LineSelection is now toggleable
            currentShortcutFlags = EventHookInstaller.ShortcutType.CommandPalette;

            // Add Open shortcut if checkbox is checked
            if (chkOverrideOpen.Checked)
            {
                currentShortcutFlags |= EventHookInstaller.ShortcutType.Open;
            }

            // Add Search shortcut if checkbox is checked
            if (chkOverrideFindReplace.Checked)
            {
                currentShortcutFlags |= EventHookInstaller.ShortcutType.Search;
            }

            // Add Line Selection if checked
            if (chkLineSelectionFix.Checked)
            {
                currentShortcutFlags |= EventHookInstaller.ShortcutType.LineSelection;
            }

            // Don't notify processes during initialization - they will be notified when they connect
        }

        private GeneralSettingsData GetGeneralSettingsObject()
        {
            return new GeneralSettingsData
            {
                CodeFolding = chkCodeFolding.Checked,
                InitCollapsed = chkInitCollapsed.Checked,
                OnlyPPC = chkOnlyPPC.Checked,
                BetterSQL = chkBetterSQL.Checked,
                AutoDark = chkAutoDark.Checked,
                AutoPair = chkAutoPairing.Checked,
                PromptForDB = chkPromptForDB.Checked,
                LintReportPath = lintReportPath,
                TNS_ADMIN = TNS_ADMIN,
                CheckEventMapping = chkEventMapping.Checked,
                CheckEventMapXrefs = chkEventMapXrefs.Checked,
                ShowClassPath = optClassPath.Checked,
                ShowClassText = optClassText.Checked,
                RememberFolds = chkRememberFolds.Checked,
                OverrideFindReplace = chkOverrideFindReplace.Checked,
                OverrideOpen = chkOverrideOpen.Checked,
                AutoCenterDialogs = chkAutoCenterDialogs.Checked,
                MultiSelection = chkMultiSelection.Checked,
                LineSelectionFix = chkLineSelectionFix.Checked,
                Theme = cmbTheme.SelectedItem?.ToString() ?? Theme.Default.ToString(),
                ThemeFilled = chkFilled.Checked,
                ShowParamNames = chkInlineParameterHints.Checked,
                MiniMapOpen = chkDocMinimap.Checked,
                UseEnhancedEditor = chkUseEnhancedEditor.Checked,
                ShowStatementNumbers = chkShowStatementNumbers.Checked
            };
        }

        private void SaveSettings()
        {
            if (isLoadingSettings) return; // Prevent saving during initial load
            if (settingsService == null) return;

            // 1. Gather and save General Settings to memory
            var generalSettingsToSave = GetGeneralSettingsObject();

            foreach (var app in AppDesignerProcesses.Values)
            {
                app.Settings = generalSettingsToSave;
            }

            settingsService.SaveGeneralSettings(generalSettingsToSave);

            // 2. Save Linter, Styler, Tooltip, and Language Extension states to memory
            if (linterManager != null) settingsService.SaveLinterStates(linterManager.LinterRules);
            if (stylerManager != null) settingsService.SaveStylerStates(stylerManager.StylerRules);
            settingsService.SaveTooltipStates(tooltipProviders);
            if (languageExtensionManager != null)
            {
                settingsService.SaveLanguageExtensionStates(languageExtensionManager.Extensions);
                settingsService.SaveLanguageExtensionConfigs(languageExtensionManager.Extensions);
            }

            // 3. Persist ALL changes to disk
            settingsService.SaveChanges();
            Debug.Log("All settings saved and persisted immediately.");

            // 4. Notify all hooked editors of auto-pairing setting changes
            NotifyAutoPairingChange(generalSettingsToSave.AutoPair);

            // 5. Notify all hooked editors of multi-selection setting changes
            NotifyMultiSelectionChange(generalSettingsToSave.MultiSelection);
        }

        // Method to notify all hooked editors of auto-pairing setting changes
        private void NotifyAutoPairingChange(bool enabled)
        {
            foreach (var appDesigner in AppDesignerProcesses.Values)
            {
                bool result = EventHookInstaller.SetAutoPairing(appDesigner.MainWindowHandle, enabled);
                Debug.Log($"Set auto-pairing ({enabled}) for process {appDesigner.ProcessId}: {result}");
            }

        }

        // Method to notify all hooked editors of multi-selection setting changes
        private void NotifyMultiSelectionChange(bool enabled)
        {
            foreach (var appDesigner in AppDesignerProcesses.Values)
            {
                foreach (var editor in appDesigner.Editors.Values)
                {
                    ScintillaManager.ToggleMultiSelection(editor, enabled);
                    Debug.Log($"Set multi-selection ({enabled}) for editor in process {appDesigner.ProcessId}");
                }
            }
        }

        // Method to notify all hooked editors of main window shortcuts setting changes
        private void NotifyMainWindowShortcutsChange(EventHookInstaller.ShortcutType shortcuts)
        {
            foreach (var appDesigner in AppDesignerProcesses.Values)
            {
                bool result = appDesigner.UpdateShortcuts(shortcuts);
                Debug.Log($"Sent main window shortcuts update ({shortcuts}) to thread {appDesigner.MainThreadId}: {result}");
            }
        }

        // Renamed from keyboard hook handlers to simple action methods
        private void collapseLevelHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.SetCurrentLineFoldStatus(activeEditor, true);
            UpdateSavedFoldsForEditor(activeEditor);
        }

        private void expandLevelHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.SetCurrentLineFoldStatus(activeEditor, false);
            UpdateSavedFoldsForEditor(activeEditor);
        }

        private void collapseAllHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.CollapseTopLevel(activeEditor);
            UpdateSavedFoldsForEditor(activeEditor);
        }

        private void expandAllHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.ExpandTopLevel(activeEditor);
            UpdateSavedFoldsForEditor(activeEditor);
        }

        private void lintCodeHandler()
        {
            if (activeEditor == null) return;
            linterManager?.ProcessLintersForActiveEditor(activeEditor, activeEditor.DataManager);
        }

        private void showBetterFindHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.ShowBetterFindDialog(activeEditor);
        }

        private void showBetterFindReplaceHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.ShowBetterFindDialog(activeEditor, enableReplaceMode: true);
        }

        internal void showStackTraceNavigatorHandler()
        {
            if (activeAppDesigner == null) return;

            try
            {
                // Check if dialog already exists and is visible
                if (stackTraceNavigatorDialog != null && !stackTraceNavigatorDialog.IsDisposed && stackTraceNavigatorDialog.Visible)
                {
                    // Bring existing dialog to front
                    stackTraceNavigatorDialog.BringToFront();
                    stackTraceNavigatorDialog.Activate();
                    return;
                }

                // Create new dialog
                var mainHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero;
                stackTraceNavigatorDialog = new StackTraceNavigatorDialog(activeAppDesigner, mainHandle);

                // Handle dialog closed event to clean up reference
                stackTraceNavigatorDialog.FormClosed += (s, e) =>
                {
                    stackTraceNavigatorDialog = null;
                };

                // Show dialog
                stackTraceNavigatorDialog.Show();
            }
            catch (Exception ex)
            {
                Debug.Log($"Error showing Stack Trace Navigator dialog: {ex.Message}");
            }
        }

        private void findNextHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.FindNext(activeEditor);
        }

        private void findPreviousHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.FindPrevious(activeEditor);
        }

        private void goToDefinitionHandler()
        {
            GoToDefinitionCommand();
        }

        private void navigateBackwardHandler()
        {
            NavigateBackwardCommand();
        }

        private void navigateForwardHandler()
        {
            NavigateForwardCommand();
        }

        private void placeBookmarkHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.PlaceBookmark(activeEditor);
        }

        private void goToPreviousBookmarkHandler()
        {
            if (activeEditor == null) return;
            ScintillaManager.GoToPreviousBookmark(activeEditor);
        }

        // Parameterless overload for shortcut service
        private void ShowCommandPalette()
        {
            ShowCommandPalette(null, null);
        }

        // This is called by the Command Palette
        private void ShowCommandPalette(object? sender, KeyPressedEventArgs? e) // Keep original args for now
        {
            if (activeAppDesigner == null) return;
            var mainHandle = activeAppDesigner.MainWindowHandle;
            var handleWrapper = new WindowWrapper(mainHandle);
            // Create the command palette dialog
            var palette = new CommandPaletteDialog(AvailableCommands, mainHandle);

            // Show the dialog
            DialogResult result = palette.ShowDialog(handleWrapper);

            // If a command was selected, execute it directly
            if (result == DialogResult.OK)
            {
                Action? selectedAction = palette.GetSelectedAction();
                if (selectedAction != null)
                {
                    try
                    {
                        selectedAction.Invoke();
                    }
                    catch (Exception ex)
                    {
                        // Handle any exceptions during command execution using AppRefiner pattern
                        Task.Delay(100).ContinueWith(_ =>
                        {
                            var handleWrapper = new WindowWrapper(mainHandle);
                            new MessageBoxDialog($"Error executing command: {ex.Message}", "Command Error", MessageBoxButtons.OK, mainHandle).ShowDialog(handleWrapper);
                        });
                    }
                }
            }
        }

        private void HandleParamNamesToggle(bool enabled)
        {
            Debug.Log($"HandleParamNamesToggle called with enabled={enabled}");
            var paramStyler = (FunctionParameterNames)stylerManager.StylerRules.First(r => r is FunctionParameterNames);

            paramStyler.Active = enabled;
            if (enabled)
            {
                // The OFF toggle cleared the displayed hints behind the styler's back —
                // drop its skip-if-unchanged state or the re-send would be suppressed
                paramStyler.InvalidateDisplayedHints();
                stylerManager.ProcessStylersForEditor(activeEditor);
            } else
            {
                int SCI_INLAYHINTCLEARALL = 2904;
                activeEditor.SendMessage(SCI_INLAYHINTCLEARALL, 0, 0);
            }
            activeEditor.ParameterNamesEnabled = enabled;
        }

        private void expandAllHandler(object? sender, KeyPressedEventArgs e)
        {
            if (activeEditor == null) return;
            ScintillaManager.ExpandTopLevel(activeEditor);
        }

        private void collapseAllHandler(object? sender, KeyPressedEventArgs e)
        {
            if (activeEditor == null) return;
            ScintillaManager.CollapseTopLevel(activeEditor);
        }

        private void expandLevelHandler(object? sender, KeyPressedEventArgs e)
        {
            if (activeEditor == null) return;
            ScintillaManager.SetCurrentLineFoldStatus(activeEditor, false);
        }

        private void collapseLevelHandler(object? sender, KeyPressedEventArgs e)
        {
            if (activeEditor == null) return;
            ScintillaManager.SetCurrentLineFoldStatus(activeEditor, true);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Stop project recovery's watches while the hooks can still remove their patch.
            // Snapshots stay on disk for running sessions.
            projectRecovery.Dispose();

            // Ask the hook DLL in each attached App Designer process to tear itself down
            // (remove subclasses/child windows, release its self-reference) BEFORE we
            // unhook. This lets the DLL be unloaded from those processes so AppRefiner
            // (and the hook DLL) can be replaced without closing App Designer.
            foreach (var appDesigner in AppDesignerProcesses.Values)
            {
                AppRefiner.Events.EventHookInstaller.DetachFromProcess(appDesigner.MainWindowHandle);
            }

            // Clean up all hooks to ensure they're properly removed
            AppRefiner.Events.EventHookInstaller.CleanupAllHooks();

            // Clean up the WinEvent hook if active
            if (winEventService != null)
            {
                winEventService.Dispose();
                winEventService = null;
            }

            // Clean up the ApplicationKeyboardService if active
            if (applicationKeyboardService != null)
            {
                applicationKeyboardService.Dispose();
                applicationKeyboardService = null;
            }

            // Dispose the savepoint debounce timer if it exists
            savepointDebounceTimer?.Dispose();
            savepointDebounceTimer = null;

            // Dispose the focus debounce timer if it exists
            focusDebounceTimer?.Dispose();
            focusDebounceTimer = null;

            // Clean up all validation retry timers
            lock (validationRetryLock)
            {
                foreach (var timer in validationRetryTimers.Values)
                {
                    timer.Dispose();
                }
                validationRetryTimers.Clear();
                validationRetryAttempts.Clear();
                validationRetryHandles.Clear();
            }

            // Dispose the Stack Trace Navigator dialog if it exists
            if (stackTraceNavigatorDialog != null && !stackTraceNavigatorDialog.IsDisposed)
            {
                stackTraceNavigatorDialog.Close();
                stackTraceNavigatorDialog.Dispose();
                stackTraceNavigatorDialog = null;
            }

            // Clear the styler processing time dictionary
            lastStylerProcessingTime.Clear();

            SaveSettings();
        }

        /// <summary>
        /// Set the directory where linting reports will be saved
        /// </summary>
        private void SetLintReportDirectory()
        {
            // Create folder browser dialog
            FolderBrowserDialog folderDialog = new()
            {
                Description = "Select directory for linting reports",
                UseDescriptionForTitle = true,
                SelectedPath = lintReportPath ?? string.Empty
            };

            // Show dialog and update path if OK
            if (folderDialog.ShowDialog() == DialogResult.OK)
            {
                lintReportPath = folderDialog.SelectedPath;
                SaveSettings(); // Save all settings

                MessageBox.Show($"Lint reports will be saved to: {lintReportPath}",
                    "Lint Report Directory Updated",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }

        private void InitTooltipOptions()
        {
            // Get all tooltip providers from the TooltipManager
            tooltipProviders = TooltipManager.Providers.ToList();

            // Update the DataGridView with the tooltip providers
            foreach (var provider in tooltipProviders)
            {
                int rowIndex = dataGridViewTooltips.Rows.Add(provider.Active, provider.Description);
                dataGridViewTooltips.Rows[rowIndex].Tag = provider;
            }
        }

        private void dataGridViewTooltips_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            dataGridViewTooltips.CommitEdit(DataGridViewDataErrorContexts.Commit);
        }

        private void dataGridViewTooltips_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0)
            {
                return;
            }
            if (e.ColumnIndex != 0)
            {
                return;
            }
            if (dataGridViewTooltips.Rows[e.RowIndex].Tag == null)
            {
                return;
            }
            if (dataGridViewTooltips.Rows[e.RowIndex].Tag is BaseTooltipProvider provider)
            {
                provider.Active = (bool)dataGridViewTooltips.Rows[e.RowIndex].Cells[0].Value;
                SaveSettings(); // Call the consolidated SaveSettings method
            }
        }

        private void EnableUIActions()
        {
            this.Invoke(() =>
            {
                btnClearLint.Enabled = true;
                btnApplyTemplate.Text = "Apply Template";
            });

        }

        private void dataGridView3_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            stylerManager?.HandleStylerGridCellContentClick(sender, e);
        }

        private void dataGridView3_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            stylerManager?.HandleStylerGridCellValueChanged(sender, e);
            SaveSettings(); // Call the consolidated SaveSettings method
        }

        private void dataGridView1_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            linterManager?.HandleLinterGridCellValueChanged(sender, e);
            SaveSettings(); // Call the consolidated SaveSettings method
        }

        private void gridRefactors_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            refactorManager?.HandleRefactorGridCellContentClick(sender, e);
        }

        private void gridExtensions_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            languageExtensionManager?.HandleExtensionGridCellContentClick(sender, e);
        }

        private void gridExtensions_CellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            languageExtensionManager?.HandleExtensionGridCellValueChanged(sender, e);
            SaveSettings(); // Call the consolidated SaveSettings method
        }

        private void btnClearLint_Click(object sender, EventArgs e)
        {
            linterManager?.ClearLintResults(activeEditor);
        }

        private void CmbTemplates_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (cmbTemplates.SelectedItem is Template selectedTemplate)
            {
                templateManager.ActiveTemplate = selectedTemplate;
                GenerateTemplateUI(); // Call helper to generate UI
            }
            else
            {
                templateManager.ActiveTemplate = null;
                pnlTemplateParams.Controls.Clear(); // Clear panel if no template selected
                currentTemplateInputControls.Clear();
            }
        }

        /// <summary>
        /// Generates the UI controls for the currently active template's parameters.
        /// </summary>
        private void GenerateTemplateUI()
        {
            pnlTemplateParams.Controls.Clear();
            currentTemplateInputControls.Clear(); // Clear previous controls

            if (templateManager.ActiveTemplate == null) return;

            var definitions = templateManager.GetParameterDefinitionsForActiveTemplate();

            if (definitions == null || definitions.Count == 0)
            {
                return;
            }

            const int labelWidth = 150;
            const int controlWidth = 200;
            const int verticalSpacing = 30;
            const int horizontalPadding = 10;
            int currentY = 10;

            foreach (var definition in definitions)
            {
                // Create label for parameter
                Label label = new()
                {
                    Text = definition.Label + ":",
                    Location = new Point(horizontalPadding, currentY + 3),
                    Size = new Size(labelWidth, 20),
                    AutoSize = false,
                    Visible = definition.IsVisible,
                    Tag = definition.Id // Store input ID in Tag for easy reference
                };
                pnlTemplateParams.Controls.Add(label);

                // Create input control based on parameter type
                Control inputControl;
                switch (definition.Type.ToLower())
                {
                    case "boolean":
                        var chkBox = new CheckBox
                        {
                            Checked = definition.CurrentValue.Equals("true", StringComparison.OrdinalIgnoreCase),
                            Location = new Point(labelWidth + (horizontalPadding * 2), currentY),
                            Size = new Size(controlWidth, 23),
                            Text = "", // No text needed since we have the label
                            Visible = definition.IsVisible,
                            Tag = definition.Id // Store input ID in Tag
                        };
                        // Add event handler to update manager and regenerate UI
                        chkBox.CheckedChanged += TemplateControl_ValueChanged;
                        inputControl = chkBox;
                        break;

                    default: // Default to TextBox for string, number, etc.
                        var txtBox = new TextBox
                        {
                            Text = definition.CurrentValue,
                            Location = new Point(labelWidth + (horizontalPadding * 2), currentY),
                            Size = new Size(controlWidth, 23),
                            Visible = definition.IsVisible,
                            Tag = definition.Id // Store input ID in Tag
                        };
                        // Add event handler to update manager and regenerate UI
                        txtBox.TextChanged += TemplateControl_ValueChanged;
                        inputControl = txtBox;
                        break;
                }

                // Add tooltip if description is available
                if (!string.IsNullOrEmpty(definition.Description))
                {
                    ToolTip tooltip = new();
                    tooltip.SetToolTip(inputControl, definition.Description);
                    tooltip.SetToolTip(label, definition.Description);
                }

                pnlTemplateParams.Controls.Add(inputControl);
                currentTemplateInputControls[definition.Id] = inputControl; // Store reference

                if (definition.IsVisible)
                {
                    currentY += verticalSpacing;
                }
            }

            // Reflow controls after initial generation
            ReflowTemplateUI();
        }

        /// <summary>
        /// Event handler for when a template parameter control's value changes.
        /// Updates the TemplateManager and potentially regenerates the UI.
        /// </summary>
        private void TemplateControl_ValueChanged(object? sender, EventArgs e)
        {
            if (sender is Control control && control.Tag is string inputId)
            {
                string newValue = "";
                if (control is CheckBox chk)
                {
                    newValue = chk.Checked ? "true" : "false";
                }
                else if (control is TextBox txt)
                {
                    newValue = txt.Text;
                }
                // Add other control types if needed

                templateManager.UpdateParameterValue(inputId, newValue);

                // Regenerate UI to handle potential changes in display conditions
                GenerateTemplateUI();
            }
        }

        /// <summary>
        /// Reflows the template parameter controls in the panel to remove gaps from hidden controls.
        /// </summary>
        private void ReflowTemplateUI()
        {
            const int verticalSpacing = 30;
            int currentY = 10;

            // Order controls based on their original definition order if possible,
            // otherwise iterate through the panel's controls.
            // Assuming controls were added in order: Label then Input for each parameter.
            var orderedIds = templateManager.GetParameterDefinitionsForActiveTemplate()?.Select(d => d.Id).ToList() ?? new List<string>();

            foreach (string id in orderedIds)
            {
                // Find the Label and Control pair for this ID
                var label = pnlTemplateParams.Controls.OfType<Label>().FirstOrDefault(lbl => lbl.Tag as string == id);
                var control = currentTemplateInputControls.TryGetValue(id, out var ctrl) ? ctrl : null;

                if (label != null && control != null)
                {
                    if (label.Visible) // Assume if label is visible, control should be too
                    {
                        label.Location = new Point(label.Location.X, currentY + 3);
                        control.Location = new Point(control.Location.X, currentY);
                        currentY += verticalSpacing;
                    }
                }
            }
        }


        private void btnApplyTemplate_Click(object? sender, EventArgs e)
        {
            if (activeEditor == null)
            {
                MessageBox.Show("No active editor to apply template to.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (templateManager.ActiveTemplate == null)
            {
                MessageBox.Show("No template selected.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Validate inputs using the manager
            if (!templateManager.ValidateInputs())
            {
                MessageBox.Show("Please fill in all required fields.", "Required Fields Missing",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Check for replacement warning only if it's not insert mode
            if (!templateManager.ActiveTemplate.IsInsertMode && !string.IsNullOrWhiteSpace(ScintillaManager.GetScintillaText(activeEditor)))
            {
                var mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
                var handleWrapper = new WindowWrapper(mainHandle);
                using var confirmDialog = new TemplateConfirmationDialog(
                    "Applying this template will replace all content in the current editor. Do you want to continue?",
                    mainHandle);

                if (confirmDialog.ShowDialog(handleWrapper) != DialogResult.Yes)
                {
                    return; // User cancelled replacement
                }
            }

            // Apply the template using the manager
            templateManager.ApplyActiveTemplateToEditor(activeEditor);
        }

        internal void ShowDeclareFunctionDialog(string? initialSearchTerm = null, bool insertExampleCall = true)
        {
            if (activeAppDesigner?.DataManager == null)
            {
                // Show message that database connection is required
                Task.Delay(100).ContinueWith(_ =>
                {
                    var mainHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero;
                    if (mainHandle != IntPtr.Zero)
                    {
                        var handleWrapper = new WindowWrapper(mainHandle);
                        new MessageBoxDialog("Declare function requires a database connection. Please connect to database first.",
                            "Database Required", MessageBoxButtons.OK, mainHandle).ShowDialog(handleWrapper);
                    }
                });
                return;
            }

            if (functionCacheManager == null)
            {
                // Show message that database connection is required
                Task.Delay(100).ContinueWith(_ =>
                {
                    var mainHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero;
                    if (mainHandle != IntPtr.Zero)
                    {
                        var handleWrapper = new WindowWrapper(mainHandle);
                        new MessageBoxDialog("There was an issue initializing the FunctionCacheManager. ",
                            "Function Cache Manager Failure", MessageBoxButtons.OK, mainHandle).ShowDialog(handleWrapper);
                    }
                });
                return;
            }

            var dataManager = activeAppDesigner.DataManager;
            var dialog = new DeclareFunctionDialog(functionCacheManager, activeAppDesigner,
                activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero, initialSearchTerm);

            try
            {
                var mainHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero;
                var handleWrapper = new WindowWrapper(mainHandle);
                var result = dialog.ShowDialog(handleWrapper);
                if (result == DialogResult.OK)
                {
                    var selectedFunction = dialog.SelectedFunction;
                    if (selectedFunction != null && activeAppDesigner != null)
                    {
                        var refactorClass = new DeclareFunction(activeEditor, selectedFunction, insertExampleCall);
                        refactorManager.ExecuteRefactor(refactorClass, activeEditor, false);
                    }

                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error showing Declare Function dialog: {ex.Message}");
            }
            finally
            {
                dialog?.Dispose();
            }
        }

        internal void ShowSmartOpenDialog()
        {
            if (activeAppDesigner?.DataManager == null)
            {
                // Show message that database connection is required
                Task.Delay(100).ContinueWith(_ =>
                {
                    var mainHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero;
                    if (mainHandle != IntPtr.Zero)
                    {
                        var handleWrapper = new WindowWrapper(mainHandle);
                        new MessageBoxDialog("Smart Open requires a database connection. Please connect to database first.",
                            "Database Required", MessageBoxButtons.OK, mainHandle).ShowDialog(handleWrapper);
                    }
                });
                return;
            }

            var dataManager = activeAppDesigner.DataManager;
            var dialog = new SmartOpenDialog(
                (options) => dataManager.GetOpenTargets(options),
                activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero,
                BypassSmartOpen);

            try
            {
                var mainHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero;
                var handleWrapper = new WindowWrapper(mainHandle);
                var result = dialog.ShowDialog(handleWrapper);
                if (result == DialogResult.OK)
                {
                    var selectedTarget = dialog.GetSelectedTarget();
                    if (selectedTarget != null && activeAppDesigner != null)
                    {
                        // Build the open target string based on the target type and object data
                        string openTargetString = BuildOpenTargetString(selectedTarget);
                        activeAppDesigner.SetOpenTarget(openTargetString);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error showing Smart Open dialog: {ex.Message}");
            }
            finally
            {
                dialog?.Dispose();
            }
        }

        private void BypassSmartOpen()
        {
            if (activeAppDesigner == null)
            {
                Debug.Log("BypassSmartOpen: No active AppDesigner process");
                return;
            }

            var originalShortcuts = currentShortcutFlags;
            try
            {
                Debug.Log("BypassSmartOpen: Starting bypass sequence");

                // Step 1: Temporarily disable SHORTCUT_OPEN for all AppDesigner processes
                var bypassShortcuts = currentShortcutFlags & ~EventHookInstaller.ShortcutType.Open;

                Debug.Log($"BypassSmartOpen: Temporarily disabling SHORTCUT_OPEN ({originalShortcuts} -> {bypassShortcuts})");
                NotifyMainWindowShortcutsChange(bypassShortcuts);
                // Step 2: Send Ctrl+O to the active App Designer main window
                var mainWindowHandle = activeAppDesigner.MainWindowHandle;
                Thread.Sleep(100);
                WinApi.SetForegroundWindow(mainWindowHandle);
                if (mainWindowHandle != IntPtr.Zero)
                {
                    Debug.Log($"BypassSmartOpen: Sending Ctrl+O to App Designer window {mainWindowHandle:X}");

                    // Send the key combination using keybd_event for global effect
                    keybd_event(VK_CONTROL, 0, 0, 0); // Ctrl down
                    keybd_event(VK_O, 0, 0, 0);       // O down  
                    keybd_event(VK_O, 0, 2, 0);       // O up (KEYEVENTF_KEYUP = 2)
                    keybd_event(VK_CONTROL, 0, 2, 0); // Ctrl up
                }
                else
                {
                    Debug.Log("BypassSmartOpen: Main window handle is null");
                }

                // Step 3: Re-enable SHORTCUT_OPEN after a short delay
                Task.Delay(100).ContinueWith(_ =>
                {
                    Debug.Log($"BypassSmartOpen: Re-enabling SHORTCUT_OPEN ({bypassShortcuts} -> {originalShortcuts})");
                    NotifyMainWindowShortcutsChange(originalShortcuts);
                });
            }
            catch (Exception ex)
            {
                Debug.Log($"BypassSmartOpen: Error during bypass: {ex.Message}");

                // Ensure shortcuts are restored even if there's an error
                NotifyMainWindowShortcutsChange(originalShortcuts);
            }
        }


        private string BuildOpenTargetString(OpenTarget target, SourceSpan? span = null)
        {
            // Build the target string based on the type
            StringBuilder sb = new();
            for (var x = 0; x < target.ObjectIDs.Length; x++)
            {
                if (target.ObjectIDs[x] == PSCLASSID.NONE) break;
                if (x > 0)
                {
                    sb.Append('.');
                }
                sb.Append(Enum.GetName(typeof(PSCLASSID), target.ObjectIDs[x]));
                sb.Append('.');
                sb.Append(target.ObjectValues[x]);
            }

            if (span.HasValue)
            {
                sb.Append($".SOURCETOKEN.{span.Value.Start.ByteIndex}");
            }

            return sb.ToString();
        }

        private void RegisterCommands(CommandManager? commandManager)
        {
            // Clear any existing commands
            AvailableCommands.Clear();

            // Add built-in commands from CommandManager (includes both built-in and plugin commands)
            if (commandManager != null)
            {
                foreach (var (commandId, commandInstance) in commandManager.GetCommands())
                {
                    // Capture the instance for the lambda
                    var currentCommand = commandInstance;

                    AvailableCommands.Add(new Command(
                        currentCommand.GetDisplayName(),
                        currentCommand.CommandDescription,
                        () =>
                        {
                            var context = CreateCommandContext();
                            commandManager.ExecuteCommand(currentCommand, context);
                        },
                        () => currentCommand.IsEnabled(CreateCommandContext())
                    )
                    {
                        RequiresActiveEditor = currentCommand.RequiresActiveEditor
                    });
                }
            }

            // Add dynamic refactoring commands using RefactorManager
            if (refactorManager != null)
            {
                foreach (var refactorInfo in refactorManager.AvailableRefactors)
                {
                    // Capture the info for the lambda
                    RefactorInfo currentRefactorInfo = refactorInfo;
                    string refactorTitle = string.IsNullOrEmpty(currentRefactorInfo.ShortcutText)
                        ? $"Refactor: {currentRefactorInfo.Name}"
                        : $"Refactor: {currentRefactorInfo.Name} ({currentRefactorInfo.ShortcutText})";
                    AvailableCommands.Add(new Command(
                            refactorTitle,
                            currentRefactorInfo.Description,
                        () =>
                        {
                            if (activeEditor != null) RunRefactor(currentRefactorInfo, activeEditor);
                        }
                    ));
                }
            }

            // Add dynamic linter commands with "Lint: " prefix
            // Need to get linters from the manager
            if (linterManager != null)
            {
                foreach (var linter in linterManager.LinterRules)
                {
                    // Capture the linter instance for the lambda
                    BaseLintRule currentLinter = linter;
                    // Enabled when there is an editor, and either the rule does not need a DB
                    // or one is connected. (Previously this was inverted: DataManager == null,
                    // which disabled every per-linter palette entry whenever a DB was connected.)
                    AvailableCommands.Add(new Command(
                            $"Lint: {currentLinter.Description}",
                            $"Run {currentLinter.Description} linting rule",
                        () =>
                        {
                            if (activeEditor != null)
                            {
                                // Need to pass current DataManager
                                linterManager?.ProcessSingleLinter(currentLinter, activeEditor, activeEditor.DataManager);
                            }
                        },
                        () => activeEditor != null
                            && (currentLinter.DatabaseRequirement != DataManagerRequirement.Required
                                || activeEditor.DataManager != null)
                        ));
                }
            }
        }

        /// <summary>
        /// Creates a CommandContext with current application state for command execution
        /// </summary>
        private CommandContext CreateCommandContext()
        {
            return new CommandContext
            {
                ActiveEditor = activeEditor,
                LinterManager = linterManager,
                StylerManager = stylerManager,
                AutoCompleteService = autoCompleteService,
                RefactorManager = refactorManager,
                SettingsService = settingsService,
                FunctionCacheManager = functionCacheManager,
                AutoSuggestSettings = autoSuggestSettings,
                MainForm = this,
                MainWindowHandle = activeAppDesigner?.MainWindowHandle ?? IntPtr.Zero,
                ActiveAppDesigner = activeAppDesigner,
                SnapshotManager = snapshotManager
            };
        }

        private void btnPlugins_Click(object sender, EventArgs e)
        {
            // Load plugins from the plugin directory
            string pluginDirectory = Path.Combine(
                Path.GetDirectoryName(Application.ExecutablePath) ?? string.Empty,
                Properties.Settings.Default.PluginDirectory);

            PluginManagerDialog dialog = new(pluginDirectory);
            dialog.ShowDialog(this);

            // Update the PluginDirectory setting and save it
            Properties.Settings.Default.PluginDirectory = dialog.PluginDirectory;
            Properties.Settings.Default.Save();

            // Reinitialize all managers whenever assemblies were actually loaded,
            // regardless of whether the dialog closed via Save or Cancel/X.
            linterManager?.InitializeLinterOptions();
            stylerManager?.InitializeStylerOptions();
            refactorManager?.InitializeRefactorOptions();

            applicationKeyboardService?.UnregisterCommandShortcuts();
            commandManager?.DiscoverAndCacheCommands();
            if (applicationKeyboardService != null)
            {
                commandManager?.InitializeCommandShortcuts(applicationKeyboardService);
            }
            RefreshCommandSurfaces();

            languageExtensionManager?.InitializeLanguageExtensions();

            TooltipManager.Initialize(force: true);
            dataGridViewTooltips.Rows.Clear();
            InitTooltipOptions();
            settingsService.LoadTooltipStates(tooltipProviders, dataGridViewTooltips);
        }

        private void RegisterRefactorShortcuts()
        {
            // Use RefactorManager to get shortcut info
            if (refactorManager == null || applicationKeyboardService == null) return;

            foreach (var refactorInfo in refactorManager.AvailableRefactors)
            {
                // Check if this refactor wants a keyboard shortcut
                if (refactorInfo.RegisterShortcut && refactorInfo.Key != Keys.None)
                {
                    // Capture info for the lambda
                    RefactorInfo currentRefactorInfo = refactorInfo;

                    // Register the shortcut using the service
                    bool registered = applicationKeyboardService?.RegisterShortcut(
                        currentRefactorInfo.Name, // Use Name for unique ID
                        currentRefactorInfo.Modifiers,
                        currentRefactorInfo.Key,
                        () => // Action lambda
                        {
                            if (activeEditor == null) return;

                            try
                            {
                                var newRefactor = (BaseRefactor?)Activator.CreateInstance(
                                    currentRefactorInfo.RefactorType,
                                    [activeEditor] // Assuming constructor takes ScintillaEditor
                                );

                                if (newRefactor != null)
                                {
                                    // Execute via manager
                                    refactorManager.ExecuteRefactor(newRefactor, activeEditor);
                                }
                                else
                                {
                                    Debug.LogError($"Failed to create instance for shortcut: {currentRefactorInfo.RefactorType.FullName}");
                                    MessageBox.Show(this, "Error creating refactor instance for shortcut.", "Refactor Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.LogException(ex, $"Error instantiating or executing refactor from shortcut: {currentRefactorInfo.RefactorType.FullName}");
                                MessageBox.Show(this, $"Error running refactor from shortcut: {ex.Message}", "Refactor Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            }
                        }
                    ) ?? false;

                    if (!registered)
                    {
                        Debug.LogWarning($"Failed to register shortcut for refactor: {currentRefactorInfo.Name}");
                    }
                }
            }
        }

        private void SetActiveEditor(IntPtr hwnd)
        {
            try
            {
                // Check if this is the same editor we already have
                if (activeEditor != null && activeEditor.hWnd == hwnd)
                {
                    // Same editor as before - just return it
                    return;
                }

                // This is a different editor or we didn't have one before
                try
                {
                    WinApi.GetWindowThreadProcessId(hwnd, out uint pid);

                    if (AppDesignerProcesses.TryGetValue(pid, out var process))
                    {
                        activeEditor = process.GetOrInitEditor(hwnd);

                        bool activeChanged = activeAppDesigner != activeEditor.AppDesignerProcess;
                        if (activeChanged)
                        {
                            stylerManager?.ClearMemberCache();
                        }

                        activeAppDesigner = activeEditor.AppDesignerProcess;
                        stylerManager.StylerRules.Where(s => s is FunctionParameterNames).First().Active = activeEditor.ParameterNamesEnabled;

                        if (activeChanged)
                        {
                            RefreshInstancesGrid(); // Active dot moved
                        }

                        // Offer the auto-connect prompt now that this App Designer is foreground.
                        // Self-guarding (already connected / previously declined / not foreground),
                        // so calling on every activation is safe — this cannot be gated on the
                        // active App Designer *changing*, because startup enumeration sets
                        // activeAppDesigner without any real focus having happened.
                        OnAppDesignerForeground(activeAppDesigner);
                        return;
                    }
                    else
                    {
                        var newProcess = new AppDesignerProcess(pid, IntPtr.Zero, GetGeneralSettingsObject(), currentShortcutFlags);
                        if (Settings.Default.useEnhancedEditor)
                        {
                            newProcess.LoadScintillaDll(AppDesignerProcess.ScintillaModsDirectory);
                        }
                        AppDesignerProcesses.Add(pid, newProcess);
                        trackedProcessIds.Add(pid);
                        WatchAppDesignerProcessExit(pid);
                        activeEditor = newProcess.GetOrInitEditor(hwnd);
                        activeEditor.AppDesignerProcess = newProcess;

                        // Initialize any other editors that were already open in this process
                        newProcess.InitExistingEditors();

                        // Apply current theme to newly created process
                        ApplyCurrentThemeToProcess(newProcess);

                        if (activeAppDesigner != activeEditor.AppDesignerProcess)
                        {
                            stylerManager?.ClearMemberCache();
                        }

                        activeAppDesigner = activeEditor.AppDesignerProcess;
                        stylerManager.StylerRules.Where(s => s is FunctionParameterNames).First().Active = activeEditor.ParameterNamesEnabled;
                        RefreshInstancesGrid(); // New instance + active dot

                        OnAppDesignerForeground(newProcess);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Debug.Log($"Error getting Scintilla editor: {ex.Message}");
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Exception in GetActiveEditor: {ex.Message}");
                return;
            }
        }



        // Check if content has changed and process if necessary
        private void CheckForContentChanges(ScintillaEditor editor)
        {
            if (editor == null) return;

            Debug.Log($"CheckForContentChanges: Called for editor {editor.RelativePath ?? "unknown"}");

            /* Update editor caption */
            var caption = WindowHelper.GetGrandparentWindowCaption(editor.hWnd);
            if (caption == "Suppress")
            {
                Thread.Sleep(1000);
                caption = WindowHelper.GetGrandparentWindowCaption(editor.hWnd);
            }

            // Capture previous caption to detect reuse of editor for different program
            var previousCaption = editor.Caption;
            editor.Caption = caption;

            // If caption changed, the CaptionChanged event handler will call CheckForContentChanges
            // recursively and do all the work. Return early to avoid duplicate processing.
            if (previousCaption != null && caption != null && !previousCaption.Equals(caption))
            {
                Debug.Log($"CheckForContentChanges: Caption changed from '{previousCaption}' to '{caption}' - " +
                         "returning early as CaptionChanged event will handle processing");
                return;
            }

            /* if (chkBetterSQL.Checked && editor.Type == EditorType.SQL)
            {
                ScintillaManager.ApplyBetterSQL(editor);
            } */

            /* Try to detect JSON if type is HTML */
            if (editor.Type == EditorType.HTML)
            {
                var contents = ScintillaManager.GetScintillaText(editor);
                if (contents != null)
                {
                    try
                    {
                        var parseResult = JsonDocument.Parse(contents);
                        ScintillaManager.SetJSONLexer(editor);
                    }
                    catch (Exception e)
                    {
                    }
                }
            }

            // Process stylers for PeopleCode with debouncing to prevent double execution
            // IMPORTANT: Clear/reset ONLY happens if we're going to re-process stylers
            // This prevents clearing indicators without re-adding them when debounced
            if (editor.Type == EditorType.PeopleCode)
            {
                var now = DateTime.UtcNow;
                if (!lastStylerProcessingTime.TryGetValue(editor, out var lastProcessed) ||
                    (now - lastProcessed).TotalMilliseconds > STYLER_PROCESSING_DEBOUNCE_MS)
                {
                    Debug.Log($"CheckForContentChanges: Processing stylers for {editor.RelativePath ?? "unknown"}");

                    // Reset styles BEFORE processing stylers. Annotations (lint results) are
                    // only re-created by an explicit lint run — a focus-driven styler pass
                    // (e.g. editor regaining focus after the command palette closes) must not
                    // wipe them, so only clear when the content actually changed.
                    if (editor.ContentDirty)
                    {
                        // Event mapping annotations are re-applied by ClearAnnotations, so they
                        // survive this pass — including the content change ProcessEventMapping
                        // itself makes when inserting its host lines.
                        ScintillaManager.ClearAnnotations(editor);
                    }
                    ScintillaManager.ResetStyles(editor);

                    // Apply dark mode if enabled
                    if (chkAutoDark.Checked)
                    {
                        ScintillaManager.SetDarkMode(editor);
                    }

                    lastStylerProcessingTime[editor] = now;
                    stylerManager?.ProcessStylersForEditor(editor);

                    // Statement-number margin tweak: swap App Designer's line-number margin to
                    // show PeopleCode statement numbers instead, refreshed on every reparse.
                    if (chkShowStatementNumbers.Checked)
                    {
                        ScintillaManager.ApplyStatementNumberMargin(editor, editor.GetParsedProgram());
                    }
                    else if (editor.StatementNumberMarginIndex >= 0)
                    {
                        ScintillaManager.RestoreLineNumberMargin(editor);
                    }
                }
                else
                {
                    var timeSinceLastProcess = (now - lastProcessed).TotalMilliseconds;
                    Debug.Log($"CheckForContentChanges: Skipping ALL processing (debounce) for {editor.RelativePath ?? "unknown"} - " +
                             $"only {timeSinceLastProcess}ms since last process (need {STYLER_PROCESSING_DEBOUNCE_MS}ms)");
                }
            }
            else
            {
                // For non-PeopleCode editors, always clear and reset (no stylers to worry about)
                ScintillaManager.ClearAnnotations(editor);
                ScintillaManager.ResetStyles(editor);

                if (chkAutoDark.Checked)
                {
                    ScintillaManager.SetDarkMode(editor);
                }

                // Not a PeopleCode editor - no statement numbers to show, restore line numbers
                // in case this window was previously showing a PeopleCode program's margin.
                if (editor.StatementNumberMarginIndex >= 0)
                {
                    ScintillaManager.RestoreLineNumberMargin(editor);
                }
            }

            FoldingManager.ProcessFolding(editor);

        }

        public void ProcessMessage(Message m)
        {
            WndProc(ref m);
        }

        /* TODO: override WndProc */
        /// <summary>
        /// Extracts the source Scintilla HWND that the hook packs into the high 32 bits of a
        /// message parameter (see AppRefinerHook/Common.h for the per-message layout).
        /// HWNDs are 32-bit values on 64-bit Windows and must be sign-extended when widened.
        /// </summary>
        internal static IntPtr UnpackHwnd(IntPtr param) => new IntPtr(unchecked((int)((long)param >> 32)));

        /// <summary>
        /// Extracts the 32-bit payload from the low half of a hook message parameter.
        /// </summary>
        internal static int UnpackValue(IntPtr param) => unchecked((int)(long)param);

        /// <summary>
        /// Packs a source editor HWND and a 32-bit payload into one message parameter,
        /// mirroring the hook's AR_PACK_HWND macro. Used when AppRefiner sends itself a
        /// hook-protocol message (e.g. re-triggering AR_FUNCTION_CALL_TIP after an insertion).
        /// </summary>
        internal static IntPtr PackHwnd(IntPtr hwnd, int value) =>
            new IntPtr(unchecked((long)(((ulong)(uint)(long)hwnd << 32) | (uint)value)));

        /// <summary>
        /// Resolves a hook notification's source editor from its Scintilla HWND.
        /// Returns null if the window is gone or belongs to an untracked process — the
        /// notification is then dropped rather than misapplied to another editor.
        /// </summary>
        private ScintillaEditor? ResolveEditorFromHwnd(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !WinApi.IsWindow(hwnd))
            {
                Debug.Log($"ResolveEditorFromHwnd: invalid source window 0x{hwnd.ToInt64():X}");
                return null;
            }

            WinApi.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!AppDesignerProcesses.TryGetValue(pid, out var process))
            {
                Debug.Log($"ResolveEditorFromHwnd: window 0x{hwnd.ToInt64():X} belongs to untracked process {pid}");
                return null;
            }

            bool isNewEditor = !process.Editors.ContainsKey(hwnd);
            var resolved = process.GetOrInitEditor(hwnd);

            // A brand-new editor resolved from a hook notification (e.g. the cursor-position
            // message fired when it opens) hasn't had a styler pass yet — without this,
            // inlay hints and indicators only appear once the user clicks into the editor
            // (the focus event) or pauses typing.
            if (isNewEditor)
            {
                CheckForContentChanges(resolved);
            }

            return resolved;
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);

            /* if message is a WM_SCN_EVENT (check the mask) */
            if ((m.Msg & WM_SCN_EVENT_MASK) == WM_SCN_EVENT_MASK)
            {
                /* remove mask */
                var eventCode = m.Msg & ~WM_SCN_EVENT_MASK;

                // The hook packs the source Scintilla HWND into the high 32 bits of one message
                // parameter (see AppRefinerHook/Common.h for the per-message layout), so each
                // notification is routed to the editor that raised it — not whichever editor
                // happens to be active, which can lag behind on rapid focus switches and may
                // even belong to a different App Designer process.
                switch (eventCode)
                {
                    case SCN_DWELLSTART:
                        {
                            var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                            if (editor == null) return;
                            Debug.Log($"SCN_DWELLSTART: {m.WParam} -- {UnpackValue(m.LParam)}");

                            /* In case a tooltip got stuck? */
                            TooltipProviders.TooltipManager.HideTooltip(editor);

                            TooltipProviders.TooltipManager.ShowTooltip(editor, m.WParam.ToInt32(), UnpackValue(m.LParam));
                        }
                        break;
                    case SCN_DWELLEND:
                        {
                            var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                            if (editor == null) return;
                            TooltipProviders.TooltipManager.HideTooltip(editor);
                        }
                        break;
                    case SCN_SAVEPOINTREACHED:
                        {
                            var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                            if (editor == null) return;
                            Debug.Log("SAVEPOINTREACHED...");
                            lock (savepointLock)
                            {
                                // Cancel any pending savepoint timer
                                savepointDebounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);

                                // Store the editor for later processing
                                pendingSaveEditor = editor;

                                // Record the time of this savepoint
                                lastSavepointTime = DateTime.Now;

                                // Start a new timer to process this savepoint after the debounce period
                                savepointDebounceTimer = new System.Threading.Timer(
                                    ProcessSavepoint, null, SAVEPOINT_DEBOUNCE_MS, Timeout.Infinite);
                            }
                        }
                        break;
                    case SCN_USERLISTSELECTION:
                        {
                            var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                            if (editor == null) return;
                            Debug.Log("User list selection received");
                            UserListType listType = (UserListType)UnpackValue(m.WParam);
                            // lParam is a pointer to a UTF8 string in the editor's process memory
                            if (m.LParam != IntPtr.Zero)
                            {
                                // Read the UTF8 string from the editor's process memory
                                string? selectedText = ScintillaManager.ReadUtf8FromMemory(editor, m.LParam, 256);

                                if (!string.IsNullOrEmpty(selectedText))
                                {
                                    Debug.Log($"User selected: {selectedText} (list type: {listType})");
                                    // Call the AutoCompleteService
                                    var refactor = autoCompleteService?.HandleUserListSelection(editor, selectedText, listType);
                                    if (refactor != null)
                                    {
                                        Task.Delay(100).ContinueWith(_ =>
                                        {
                                            // Execute via RefactorManager
                                            refactorManager?.ExecuteRefactor(refactor, editor);
                                        }, TaskScheduler.Default); // Use default scheduler
                                    }
                                }
                            }

                            if (editor.FunctionCallTipActive && editor.FunctionCallNode != null && editor.FunctionCallTipProgram != null)
                            {
                                var currentCursorLine = ScintillaManager.GetLineFromPosition(editor, ScintillaManager.GetCursorPosition(editor));
                                if (currentCursorLine != editor.FunctionCallNode.SourceSpan.Start.Line)
                                {
                                    editor.FunctionCallTipActive = false;
                                    editor.FunctionCallNode = null;
                                    editor.FunctionCallStartPosition = 0;
                                    editor.FunctionCallTipProgram = null;
                                }
                                else
                                {
                                    TooltipManager.ShowFunctionCallTooltip(editor, editor.FunctionCallTipProgram, editor.FunctionCallNode, ScintillaManager.GetCursorPosition(editor));
                                }
                            }
                        }
                        break;
                    case SCN_AUTOCSELECTION:
                        {
                            var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                            if (editor == null) return;
                            Debug.Log("Autocomplete selection received");

                            // Read the selected text from lParam (pointer to UTF8 string)
                            if (m.LParam != IntPtr.Zero)
                            {
                                string? selectedText = ScintillaManager.ReadUtf8FromMemory(editor, m.LParam, 256);

                                if (!string.IsNullOrEmpty(selectedText))
                                {
                                    // Cancel autocomplete to prevent Scintilla from auto-inserting the full display text
                                    // We'll let our existing handlers insert only the correct portion
                                    ScintillaManager.CancelUserList(editor);

                                    // Get context from editor
                                    var context = editor.ActiveAutoCompleteContext;

                                    int currentPos = ScintillaManager.GetCursorPosition(editor);

                                    // Low half of wParam carries scn->position from the hook: the authoritative
                                    // start of the word being completed (covers characters typed while the list
                                    // was open).
                                    int completionStart = UnpackValue(m.WParam);
                                    int lengthEntered = 0;
                                    if (completionStart >= 0 && completionStart <= currentPos)
                                    {
                                        lengthEntered = currentPos - completionStart;
                                    }
                                    else
                                    {
                                        Debug.Log($"Autocomplete selection: invalid completion start {completionStart} (cursor {currentPos}), inserting without prefix removal");
                                    }
                                    Debug.Log($"Autocomplete selected: {selectedText} (context: {context}, lengthEntered: {lengthEntered})");

                                    // Delete the characters the user already typed (lengthEntered)
                                    // This prevents duplication like %%filepath when user typed %file and selected %filepath
                                    if (lengthEntered > 0)
                                    {
                                        int deleteStart = currentPos - lengthEntered;
                                        if (deleteStart >= 0)
                                        {
                                            ScintillaManager.DeleteRange(editor, deleteStart, lengthEntered);
                                            Debug.Log($"Deleted {lengthEntered} characters from position {deleteStart}");
                                        }
                                    }

                                    // Convert context to UserListType for routing to existing handlers
                                    UserListType convertedListType = context switch
                                    {
                                        AutoCompleteContext.AppPackage => UserListType.AppPackage,
                                        AutoCompleteContext.Variable => UserListType.Variable,
                                        AutoCompleteContext.ObjectMembers => UserListType.ObjectMembers,
                                        AutoCompleteContext.SystemVariables => UserListType.SystemVariables,
                                        AutoCompleteContext.FunctionNames => UserListType.FunctionNames,
                                        AutoCompleteContext.DefinitionName => UserListType.DefinitionName,
                                        AutoCompleteContext.AnnotationType => UserListType.AnnotationType,
                                        _ => UserListType.QuickFix  // Fallback (should never happen)
                                    };

                                    // Route to existing handler, which inserts the selected text at the
                                    // cursor (the typed prefix was already removed above).
                                    var refactor = autoCompleteService?.HandleUserListSelection(editor, selectedText, convertedListType);
                                    if (refactor != null)
                                    {
                                        Task.Delay(100).ContinueWith(_ =>
                                        {
                                            // Execute via RefactorManager
                                            refactorManager?.ExecuteRefactor(refactor, editor);
                                        }, TaskScheduler.Default);
                                    }

                                    // Handle function call tips (same as UserListSelection)
                                    if (editor.FunctionCallTipActive && editor.FunctionCallNode != null)
                                    {
                                        var currentCursorLine = ScintillaManager.GetLineFromPosition(editor,
                                            ScintillaManager.GetCursorPosition(editor));
                                        if (currentCursorLine != editor.FunctionCallNode.SourceSpan.Start.Line)
                                        {
                                            editor.FunctionCallTipActive = false;
                                            editor.FunctionCallNode = null;
                                            editor.FunctionCallStartPosition = 0;
                                            editor.FunctionCallTipProgram = null;
                                        }
                                        else
                                        {
                                            TooltipManager.ShowFunctionCallTooltip(editor,
                                                editor.FunctionCallTipProgram, editor.FunctionCallNode, ScintillaManager.GetCursorPosition(editor));
                                        }
                                    }
                                }

                                // Clear context after handling
                                editor.ActiveAutoCompleteContext = AutoCompleteContext.None;
                            }
                        }
                        break;

                    case SCN_AUTOCCOMPLETED:
                        {
                            var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                            if (editor == null) return;
                            Debug.Log("Autocomplete completed");
                            // Clear context when autocomplete finishes
                            editor.ActiveAutoCompleteContext = AutoCompleteContext.None;
                        }
                        break;
                }
            }
            else if (m.Msg == AR_APP_PACKAGE_SUGGEST)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                /* Handle app package suggestion request */
                Debug.Log($"Received app package suggest message. WParam: {m.WParam}, LParam: {m.LParam}");

                // WParam contains the current cursor position
                int position = m.WParam.ToInt32();

                // Call the AutoCompleteService
                autoCompleteService.ShowAppPackageSuggestions(editor, position);
            }
            else if (m.Msg == AR_VARIABLE_SUGGEST)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                // Check if variable suggestions are enabled
                if (!autoSuggestSettings.VariableSuggestions) return;

                /* Handle variable suggestion request */
                Debug.Log($"Received variable suggest message. WParam: {m.WParam}, LParam: {m.LParam}");

                // WParam contains the current cursor position
                int position = m.WParam.ToInt32();

                // Call the AutoCompleteService
                autoCompleteService.ShowVariableSuggestions(editor, position);
            }
            else if (m.Msg == AR_CREATE_SHORTHAND)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                if (editor == null || autoCompleteService == null) return;

                /* Handle create shorthand detection */
                Debug.Log($"Received create shorthand message. WParam: {m.WParam}, LParam: {m.LParam}");

                // Low half of wParam contains auto-pairing status (bool)
                bool autoPairingEnabled = UnpackValue(m.WParam) != 0;

                // LParam contains the current cursor position
                int position = m.LParam.ToInt32();

                // Call the AutoCompleteService
                var refactor = autoCompleteService.PrepareCreateAutoCompleteRefactor(editor, position, autoPairingEnabled);
                if (refactor != null)
                {
                    // Execute via RefactorManager
                    refactorManager?.ExecuteRefactor(refactor, editor);

                    /* Move the cursor backwards 1 */
                    if (editor.AppDesignerProcess.Settings.AutoPair)
                    {
                        ScintillaManager.SetCursorPosition(editor, ScintillaManager.GetCursorPosition(editor) - 1);
                    }
                }
            }
            else if (m.Msg == AR_MSGBOX_SHORTHAND)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                if (editor == null || autoCompleteService == null) return;

                /* Handle create shorthand detection */
                Debug.Log($"Received MsgBox shorthand message. WParam: {m.WParam}, LParam: {m.LParam}");

                // Low half of wParam contains auto-pairing status (bool)
                bool autoPairingEnabled = UnpackValue(m.WParam) != 0;

                // LParam contains the current cursor position
                int position = m.LParam.ToInt32();

                // Call the AutoCompleteService
                var refactor = autoCompleteService.PrepareMsgBoxAutoCompleteRefactor(editor, position, autoPairingEnabled);
                if (refactor != null)
                {
                    // Execute via RefactorManager
                    refactorManager?.ExecuteRefactor(refactor, editor);
                    ScintillaManager.SetCursorPosition(editor, ScintillaManager.GetCursorPosition(editor) - 3);
                }
            }
            else if (m.Msg == AR_CONCAT_SHORTHAND)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                if (editor == null || autoCompleteService == null) return;

                /* Handle create shorthand detection */
                Debug.Log($"Received concat shorthand message. WParam: {m.WParam}, LParam: {m.LParam}");

                /* Concat expansion is powered by custom PeopleCode parser rules to detect the concat expression and its type (+=, -=, |=) */
                // Call the AutoCompleteService
                var refactor = autoCompleteService.PrepareConcatAutoCompleteRefactor(editor);
                if (refactor != null)
                {
                    // Execute via RefactorManager
                    Task.Delay(250).ContinueWith(_ =>
                    {
                        // Execute via RefactorManager
                        refactorManager?.ExecuteRefactor(refactor, editor);
                    }, TaskScheduler.Default); // Use default scheduler
                }
            }
            else if (m.Msg == AR_DOC_MODIFIED)
            {
                // High-frequency posted notification (one per text change) — just flip the
                // dirty flag so content/parse caches know to refresh on next access.
                // Resolve WITHOUT initializing unknown editors: this can fire for editors
                // AppRefiner hasn't adopted yet, and initialization here would be wasted work.
                var hwnd = UnpackHwnd(m.WParam);
                WinApi.GetWindowThreadProcessId(hwnd, out uint modifiedPid);
                if (AppDesignerProcesses.TryGetValue(modifiedPid, out var modifiedProcess)
                    && modifiedProcess.Editors.TryGetValue(hwnd, out var modifiedEditor))
                {
                    modifiedEditor.MarkContentDirty();
                }
            }
            else if (m.Msg == AR_TYPING_PAUSE)
            {
                /* Handle typing pause detection */
                int position = m.WParam.ToInt32();
                int line = UnpackValue(m.LParam);

                // This message is POSTED by the hook (debounced timer), so it can arrive after
                // focus has moved — resolving the source editor here matters even more than
                // for the sent notifications.
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null) return;

                Debug.Log($"User stopped typing at position {position}, line {line}");

                // Note: no content read here — CheckForContentChanges → GetParsedProgram
                // fetches the document itself, so a read here would be a redundant
                // full cross-process copy

                var lastKnownKey = $"{editor.AppDesignerProcess.ProcessId}:{editor.Caption}";

                lastKnownPositions[lastKnownKey] = (ScintillaManager.GetFirstVisibleLine(editor), ScintillaManager.GetCursorPosition(editor));

                // Process the editor content now that typing has paused
                // This replaces the periodic scanning from the timer
                CheckForContentChanges(editor);
            }
            else if (m.Msg == AR_BEFORE_DELETE_ALL)
            {
                Debug.Log("Received before delete all message");
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                if (editor == null) return;
                // Full-document replace destroys display-side artifacts (inlay hints) —
                // bump the reset counter so cached "already sent" state is invalidated
                editor.MarkDocumentReset();
                UpdateSavedFoldsForEditor(editor);
            }

            else if (m.Msg == AR_FOLD_MARGIN_CLICK)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null) return;
                UpdateSavedFoldsForEditor(editor);
            }
            else if (m.Msg == AR_INSERT_CHECK)
            {
                // wParam is a pointer that is only valid in the SENDER's process — resolving the
                // source editor (rather than using activeEditor) is what guarantees we read it
                // with the right process handle.
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null) return;
                if (editor.Type == EditorType.PeopleCode)
                {
                    // Plain read of the hook's 24-byte payload — never wrap hook/Scintilla
                    // pointers in RemoteBuffer, which owns (and frees) its memory
                    byte[]? insertCheckData = editor.AppDesignerProcess.ReadMemory(m.WParam, 24);
                    if (insertCheckData == null)
                    {
                        Debug.Log("AR_INSERT_CHECK: failed to read insert check data from sender process");
                        return;
                    }

                    var pasteStart = (IntPtr)BitConverter.ToInt64(insertCheckData, 0);
                    var length = (IntPtr)BitConverter.ToInt64(insertCheckData, 8);
                    var pasteEnd = pasteStart + length;
                    var textPointer = (IntPtr)BitConverter.ToInt64(insertCheckData, 16);

                    var lineText = ScintillaManager.GetCurrentLineText(editor);
                    var relativeLinePosition = pasteStart - ScintillaManager.GetLineStartIndex(editor, ScintillaManager.GetCurrentLineNumber(editor));

                    PeopleCodeLexer lexer = new PeopleCodeLexer(lineText);
                    PeopleCodeParser.SelfHosted.PeopleCodeParser parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(lexer.TokenizeAll());
                    var program = parser.ParseProgram();
                    var literalNode = program.FindDescendants<LiteralNode>().FirstOrDefault(n => n.SourceSpan.ContainsPosition((int)relativeLinePosition));
                    if (literalNode != null && literalNode.LiteralType == LiteralType.String)
                    {
                        byte[]? textData = editor.AppDesignerProcess.ReadMemory(textPointer, (int)length);
                        if (textData == null)
                        {
                            Debug.Log("AR_INSERT_CHECK: failed to read insert text from sender process");
                            return;
                        }
                        string originalText = Encoding.UTF8.GetString(textData);

                        Debug.Log($"Text insert check at position: {m.WParam}, length: {m.LParam}");
                        string newText = originalText;
                        var parsedSQL = SQLHelper.ParseSQL(originalText);
                        if (parsedSQL != null)
                        {
                            Debug.Log("Parsed SQL successfully, applying formatting refactor");

                            FormatConfig formatConfig = FormatConfig.Builder().Indent("")
                            .Uppercase(true)
                            .LinesBetweenQueries(0)
                            .MaxColumnLength(int.MaxValue)
                            .Build();

                            var formatted = SqlFormatter.Of(Dialect.StandardSql)
                            .Extend(cfg => cfg.PlusSpecialWordChars("%").PlusNamedPlaceholderTypes(new string[] { ":" }).PlusOperators(new string[] { "%Concat" }))
                            .Format(originalText, formatConfig).Replace("\n", " ");
                            if (string.IsNullOrEmpty(formatted))
                            {
                                return;
                            }
                            newText = formatted;
                        }

                        if (newText[0] == '[' || newText[0] == '{')
                        {
                            /* parse the JSON using system.text.json and re-serialize it so that it is all one line */
                            try
                            {
                                var jsonNode = JsonNode.Parse(newText);
                                newText = jsonNode.ToJsonString(new JsonSerializerOptions
                                {
                                    WriteIndented = false
                                });
                            }
                            catch { }

                        }

                        /* strip all carriage returns/new lines */
                        newText = newText.Replace("\"", "\"\"");
                        newText = newText.Replace("\r\n", "\" | Char(13) | Char(10) | \"");
                        newText = newText.Replace("\r", "\" | Char(13) | \"").Replace("\n", "\" | Char(10) | \"");
                        

                        // Shared buffer: hold the lock for the full write → send sequence
                        lock (editor.AppDesignerProcess.MemoryManager.SyncRoot)
                        {
                            var replacementBuffer = editor.AppDesignerProcess.MemoryManager.GetOrCreateBuffer("pasteReplaceBuffer", (uint)Encoding.UTF8.GetByteCount(newText) + 1);
                            replacementBuffer.Reset();

                            replacementBuffer.WriteString(newText, Encoding.UTF8);

                            int SCI_CHANGEINSERTION = 2672;
                            editor.SendMessage(SCI_CHANGEINSERTION, (IntPtr)(replacementBuffer.WriteOffset - 1), replacementBuffer.Address);
                        }
                    }
                }
            }
            else if (m.Msg == AR_KEY_COMBINATION)
            {
                // Only process if we have an active editor
                if ((activeEditor == null || !activeEditor.IsValid()) && activeAppDesigner == null) return;

                // Simple throttling to prevent rapid duplicates
                var now = DateTime.UtcNow;
                if ((now - _lastShortcutTime).TotalMilliseconds < SHORTCUT_THROTTLE_MS)
                {
                    return; // Skip very rapid duplicates
                }
                _lastShortcutTime = now;

                Debug.Log($"Key combination detected: {m.WParam:X}, source: {m.LParam}");

                if (applicationKeyboardService != null)
                {
                    applicationKeyboardService.ProcessKeyMessage(m.WParam.ToInt32());
                }
            }
            else if (m.Msg == AR_CURSOR_POSITION_CHANGED)
            {
                // Posted (debounced) by the hook — resolve the source editor
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.WParam));
                if (editor == null) return;

                // Extract first visible line from wParam's low half, cursor position from lParam
                int firstVisibleLine = UnpackValue(m.WParam);
                int cursorPosition = m.LParam.ToInt32();

                // Update last known positions
                var lastKnownKey = $"{editor.AppDesignerProcess.ProcessId}:{editor.Caption}";
                lastKnownPositions[lastKnownKey] = (firstVisibleLine, cursorPosition);

                Debug.Log($"Cursor position changed: first visible line {firstVisibleLine}, position {cursorPosition}");

                if (editor.Type != EditorType.PeopleCode)
                {
                    return; // Code past here is only for PeopleCode editors
                }

                if (editor.FunctionCallTipActive)
                {
                    var calltipLine = editor.FunctionCallNode.SourceSpan.Start.Line;
                    var currentLine = ScintillaManager.GetCurrentLineNumber(editor);

                    if (currentLine != calltipLine || cursorPosition < editor.FunctionCallStartPosition)
                    {
                        /* Cancel out the call tip, user went elsewhere */
                        editor.FunctionCallTipActive = false;
                        editor.FunctionCallNode = null;
                        editor.FunctionCallTipProgram = null;
                        TooltipManager.HideTooltip(editor);
                    }

                }

                // Check if cursor is inside an interpolated string
                var currentLineText = ScintillaManager.GetCurrentLineText(editor);
                var relativeLinePosition = cursorPosition - ScintillaManager.GetLineStartIndex(editor, ScintillaManager.GetCurrentLineNumber(editor));

                PeopleCodeLexer lexer = new PeopleCodeLexer(currentLineText);
                PeopleCodeParser.SelfHosted.PeopleCodeParser parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(lexer.TokenizeAll());
                var program = parser.ParseProgram();
                bool isInsideInterpolatedString = program.FindDescendants<InterpolatedStringNode>().Any(n => n.SourceSpan.ContainsPosition(relativeLinePosition));

                /* If we used to be in one, but aren't anymore... */
                if (!isInsideInterpolatedString)
                {
                    /* Check if the text has $" anywhere */
                    var fullText = ScintillaManager.GetScintillaText(editor);
                    if (fullText != null && fullText.Contains("$\""))
                    {
                        if (refactorManager != null)
                        {
                            refactorManager.ExecuteRefactor(new ExpandInterpolatedStrings(editor), editor);
                        }
                    }
                    /* Execute the ExpandInterpolatedString  refactor */
                }

            }
            else if (m.Msg == AR_FUNCTION_CALL_TIP)
            {
                if (TooltipManager.IgnoreNextCallTip)
                {
                    TooltipManager.IgnoreNextCallTip = false;
                    return;
                }

                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || editor.Type != EditorType.PeopleCode) return;

                // Check if function signatures are enabled
                if (!autoSuggestSettings.FunctionSignatures) return;

                // wParam contains the cursor position
                int position = m.WParam.ToInt32();
                // Low half of lParam contains the character ('(', ')', or ',')
                char character = (char)UnpackValue(m.LParam);

                Debug.Log($"Function call tip: character='{character}' at position={position}");
                if (character == ')')
                {
                    // Check for method extension pattern at current position
                    if (TypeExtensionManager != null)
                    {
                        try
                        {
                            // Use unified helper method
                            bool transformed = TryFindAndTransformExtension(
                                editor,
                                position,
                                LanguageExtensionType.Method
                            );

                            if (transformed)
                            {
                                Debug.Log("Successfully executed method extension transform");
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.LogException(ex, "Error checking for method extension on ')'");
                        }
                    }

                    // Always clear function call tip state (existing behavior)
                    editor.FunctionCallTipActive = false;
                    editor.FunctionCallNode = null;
                    editor.FunctionCallTipProgram = null;
                    TooltipManager.HideTooltip(editor);
                }
                else
                {
                    try
                    {
                        // Get the current document text
                        string content = ScintillaManager.GetScintillaText(editor) ?? "";
                        if (string.IsNullOrEmpty(content))
                        {
                            Debug.Log("No content available for variable suggestions.");
                            return;
                        }

                        // Parse the current document to get AST
                        var lexer = new PeopleCodeLexer(content);
                        var tokens = lexer.TokenizeAll();
                        var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                        var program = parser.ParseProgram();

                        RunTypeInference(editor, program, languageExtensionManager);

                        var targetFunction = program.FindNodes(n => n is FunctionCallNode && n.SourceSpan.ContainsPosition(position) && n.SourceSpan.Start.ByteIndex < position).OrderBy(n => n.SourceSpan.Length).FirstOrDefault();
                        var targetCreationNode = program.FindNodes(n => n is ObjectCreationNode && n.SourceSpan.ContainsPosition(position) && n.SourceSpan.Start.ByteIndex < position).OrderBy(n => n.SourceSpan.Length).FirstOrDefault();

                        bool isCreateMoreSpecific = (targetFunction != null && targetCreationNode != null && targetCreationNode.SourceSpan.Length < targetFunction.SourceSpan.Length);

                        if (targetFunction != null && targetFunction is FunctionCallNode fcn && !isCreateMoreSpecific)
                        {
                            editor.FunctionCallTipProgram = program;
                            editor.FunctionCallNode = fcn;
                            editor.FunctionCallTipActive = true;
                            editor.FunctionCallStartPosition = ScintillaManager.GetCursorPosition(editor);
                            TooltipManager.ShowFunctionCallTooltip(editor, program, fcn, position);
                        }
                        else if (targetCreationNode != null && targetCreationNode is ObjectCreationNode ocn)
                        {
                            FunctionCallNode fakeFCN = new FunctionCallNode(ocn, ocn.Arguments) { SourceSpan = ocn.SourceSpan };
                            foreach (var attr in ocn.Attributes)
                            {
                                fakeFCN.Attributes.Add(attr.Key, attr.Value);
                            }
                            fakeFCN.FirstToken = ocn.FirstToken;
                            fakeFCN.LastToken = ocn.LastToken;
                            editor.FunctionCallTipProgram = program;
                            editor.FunctionCallNode = fakeFCN;
                            editor.FunctionCallTipActive = true;
                            editor.FunctionCallStartPosition = ScintillaManager.GetCursorPosition(editor);

                            TooltipManager.ShowFunctionCallTooltip(editor, program, fakeFCN, position);
                        }

                    }
                    catch (Exception ex) { }
                }
            }
            else if (m.Msg == AR_OBJECT_MEMBERS)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                // Check if object member suggestions are enabled
                if (!autoSuggestSettings.ObjectMembers) return;

                /* Handle object member suggestion request */
                Debug.Log($"Received object member suggest message. WParam: {m.WParam}, LParam: {m.LParam}");

                // WParam contains the current cursor position
                int position = m.WParam.ToInt32();

                try
                {
                    // Get the current document text
                    string content = ScintillaManager.GetScintillaText(editor) ?? "";
                    if (string.IsNullOrEmpty(content))
                    {
                        Debug.Log("No content available for object member suggestions.");
                        return;
                    }

                    // Parse the current document to get AST
                    var lexer = new PeopleCodeLexer(content);
                    var tokens = lexer.TokenizeAll();
                    var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                    var program = parser.ParseProgram();

                    RunTypeInference(editor, program, languageExtensionManager);

                    // Find the node just before the '.'. Ctrl+Space can come with a partial member
                    // name already typed after it (&x.Us), so step back over that first.
                    var dotPosition = position - ScintillaManager.CountIdentifierBytesBeforePosition(editor, position);
                    var targetPosition = dotPosition - 1;
                    var nodeBeforeDot = program.FindNodes(n => n.SourceSpan.ContainsPosition(targetPosition))
                        .LastOrDefault();

                    if (nodeBeforeDot != null)
                    {
                        var typeInfo = AstNodeExtensions.GetInferredType(nodeBeforeDot);

                        /* We need to work out the minimum visibility for methods/properties */
                        var maxVisibility = MemberVisibility.Public;

                        if (typeInfo is AppClassTypeInfo act && program.AppClass != null)
                        {
                            var typeResolver = editor.AppDesignerProcess.TypeResolver;
                            var currentQualifiedName = TypeInferenceRunner.DetermineQualifiedName(program, editor);
                            var activeClassTypeInfo = AppClassTypeInfo.CreateWithInheritanceChain(currentQualifiedName, typeResolver, typeResolver.Cache);

                            if (activeClassTypeInfo.InheritanceChain.Any(e => e.QualifiedName == act.QualifiedName))
                            {
                                maxVisibility = MemberVisibility.Protected;
                            }

                            if (activeClassTypeInfo.QualifiedName == act.QualifiedName)
                            {
                                maxVisibility = MemberVisibility.Private;
                            }
                        }

                        if (typeInfo != null)
                        {
                            Debug.Log($"Found type {typeInfo.Name} before dot at position {targetPosition}");

                            autoCompleteService.ShowObjectMembers(editor, position, typeInfo, maxVisibility);
                        }
                        else
                        {
                            Debug.Log($"No type information available for node at position {targetPosition}");
                        }
                    }
                    else
                    {
                        Debug.Log($"No AST node found at position {targetPosition}");
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, "Error processing object member suggestion");
                }
            }
            else if (m.Msg == AR_SYSTEM_VARIABLE_SUGGEST)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                if (editor.Type != EditorType.PeopleCode) return;

                // Check if system variable suggestions are enabled
                if (!autoSuggestSettings.SystemVariables) return;

                /* Handle system variable suggestion request */
                Debug.Log($"Received system variable suggest message. WParam: {m.WParam}, LParam: {m.LParam}");

                // WParam contains the current cursor position
                int position = m.WParam.ToInt32();

                try
                {
                    // Get the current document text
                    string content = ScintillaManager.GetScintillaText(editor) ?? "";
                    if (string.IsNullOrEmpty(content))
                    {
                        Debug.Log("No content available for system variable suggestions.");
                        return;
                    }

                    // Parse the current document to get AST
                    var lexer = new PeopleCodeLexer(content);
                    var tokens = lexer.TokenizeAll();
                    var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                    var program = parser.ParseProgram();

                    RunTypeInference(editor, program, languageExtensionManager);

                    // Try to determine expected type from context
                    // For now, use AnyTypeInfo to show all system variables
                    // TODO: Enhance to detect expected type from assignment/parameter context
                    var expectedType = PeopleCodeTypeInfo.Types.AnyTypeInfo.Instance;

                    Debug.Log($"Showing system variables with expected type: {expectedType.Name}");
                    autoCompleteService.ShowSystemVariables(editor, program, position, expectedType);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, "Error processing system variable suggestion");
                }
            }
            else if (m.Msg == AR_FUNCTION_SUGGEST)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                // Manual trigger only (Ctrl+Space on a plain identifier) — explicit user
                // intent, so no AutoSuggestSettings gate
                int position = m.WParam.ToInt32();

                try
                {
                    // GetParsedProgram inside the service is hash-cached and needs no type
                    // inference, unlike the char-typed suggest handlers above
                    autoCompleteService.ShowFunctionSuggestions(editor, position);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, "Error processing function name suggestion");
                }
            }
            else if (m.Msg == AR_DEFINITION_SUGGEST)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                // Always on (no AutoSuggestSettings flag); the service gates on the database
                int position = m.WParam.ToInt32();

                try
                {
                    autoCompleteService.ShowDefinitionNameSuggestions(editor, position);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, "Error processing definition name suggestion");
                }
            }
            else if (m.Msg == AR_ANNOTATION_SUGGEST)
            {
                var editor = ResolveEditorFromHwnd(UnpackHwnd(m.LParam));
                if (editor == null || autoCompleteService == null) return;

                // Always on (no AutoSuggestSettings flag)
                int position = m.WParam.ToInt32();

                try
                {
                    autoCompleteService.ShowAnnotationTypeSuggestions(editor, position);
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, "Error processing annotation type suggestion");
                }
            }
            else if (m.Msg == AR_SCINTILLA_ALREADY_LOADED)
            {
                IntPtr moduleHandle = m.WParam;
                Debug.Log($"Callback: Scintilla.dll is already loaded from the requested location (handle: 0x{moduleHandle:X}) - no replacement needed");
                RefreshInstancesGrid(); // Enhanced column re-evaluates module paths
            }
            else if (m.Msg == AR_SCINTILLA_LOAD_SUCCESS)
            {
                IntPtr moduleHandle = m.WParam;
                Debug.Log($"Callback: Scintilla.dll loaded successfully at 0x{moduleHandle:X}");
                RefreshInstancesGrid(); // Enhanced column re-evaluates module paths
            }
            else if (m.Msg == AR_SCINTILLA_LOAD_FAILED)
            {
                uint errorCode = (uint)m.WParam.ToInt32();
                Debug.Log($"Callback: Scintilla.dll load failed, error code {errorCode} (0x{errorCode:X})");
            }
            else if (m.Msg == AR_SCINTILLA_IN_USE)
            {
                Debug.Log("Callback: Scintilla.dll is in use (active windows exist, cannot replace)");
            }
            else if (m.Msg == AR_SCINTILLA_NOT_FOUND)
            {
                // Unpack version from wParam/lParam
                int major = (int)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                int minor = (int)(m.WParam.ToInt64() & 0xFFFF);
                int build = (int)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                int revision = (int)(m.LParam.ToInt64() & 0xFFFF);
                string version = $"{major}.{minor}.{build}.{revision}";

                Debug.Log($"Callback: Target Scintilla.dll file not found (version {version})");
            }
            else if (m.Msg == AR_SUBCLASS_ACK)
            {
                HandleSubclassAck(UnpackHwnd(m.WParam), (EventHookInstaller.SubclassAckFlags)(uint)UnpackValue(m.WParam), m.LParam);
            }
            else if (m.Msg == AR_PROJECT_CHANGED)
            {
                // lParam identifies the App Designer instance (its main window).
                IntPtr mainWindow = m.LParam;
                var source = AppDesignerProcesses.Values.FirstOrDefault(p => p.MainWindowHandle == mainWindow);
                source?.OnProjectChanged(m.WParam != IntPtr.Zero);
            }
            else if (m.Msg == AR_APP_CLOSED)
            {
                // A normal close (the user answered App Designer's save prompt); a crash never
                // sends this. Its exit code follows separately and can't tell the two apart.
                try
                {
                    projectRecovery.OnClosedNormally((uint)m.WParam.ToInt64());
                }
                catch (Exception ex)
                {
                    Debug.Log($"ProjectRecovery: close handling failed: {ex.Message}");
                }
            }
            else if (m.Msg == AR_EDITOR_DESTROYED)
            {
                // In-process destroy signal from the hook's editor subclass — the WinEvent
                // destroy notification is not reliably delivered for editor closes, so this
                // is the authoritative eviction (and enhanced-swap retry) trigger.
                var destroyedHwnd = UnpackHwnd(m.WParam);
                Debug.Log($"Hook reported editor window 0x{destroyedHwnd.ToInt64():X} destroyed");
                HandleWindowDestroyedEvent(null, destroyedHwnd);
            }

            if (HandleAppDesignerMenuMessage(ref m)) return;

            const int WM_AR_COMBO_BUTTON_CLICKED = 2519;
            if (m.Msg == WM_AR_COMBO_BUTTON_CLICKED)
            {
                // Handle button click
                Debug.Log("Button clicked!");
            }
            else if (m.Msg == AR_CONTEXT_MENU_OPTION)
            {
                int optionId = m.WParam.ToInt32();
                int toggleState = m.LParam.ToInt32();

                switch (optionId)
                {
                    case IDM_COMMAND_PALETTE:
                        Debug.Log("Command Palette selected from context menu");
                        BeginInvoke(new Action(() =>
                        {
                            ShowCommandPalette();
                        }));
                        break;

                    case IDM_MINIMAP:
                        Debug.Log($"Minimap toggle: {(toggleState != 0 ? "enabled" : "disabled")}");
                        // Minimap toggle is already handled in C++ hook
                        break;

                    case IDM_PARAM_NAMES:
                        Debug.Log($"Param Names toggle: {(toggleState != 0 ? "enabled" : "disabled")}");
                        HandleParamNamesToggle(toggleState != 0);
                        break;

                    default:
                        Debug.Log($"Unknown context menu option: {optionId}");
                        break;
                }
            }
        }

        // "AppRefiner" menu on App Designer's menu bar; layouts are in AppRefinerHook/Common.h
        private const int AR_MENU_QUERY = 2540;   // wParam=main window, lParam=active MDI child
        private const int AR_MENU_COMMAND = 2541; // wParam=command ID, lParam=PACK(main window, active MDI child)
        private const int AR_MENU_READY = 2542;   // lParam=main window
        private readonly AppDesignerMenu appDesignerMenu = new();

        private bool HandleAppDesignerMenuMessage(ref Message m)
        {
            switch (m.Msg)
            {
                case AR_MENU_QUERY:
                    // App Designer's UI thread is waiting on this
                    if (CreateMenuContext(m.WParam, m.LParam) is CommandContext queryContext)
                    {
                        appDesignerMenu.SendEnabledItems(m.WParam, Handle, queryContext);
                    }
                    return true;

                case AR_MENU_COMMAND:
                    int id = m.WParam.ToInt32();
                    IntPtr mainWindow = UnpackHwnd(m.LParam);
                    IntPtr mdiChild = new(UnpackValue(m.LParam));
                    BeginInvoke(() => RunMenuCommand(id, mainWindow, mdiChild));
                    return true;

                case AR_MENU_READY:
                    appDesignerMenu.SendContents(m.LParam, Handle);
                    return true;
            }
            return false;
        }

        private AppDesignerProcess? FindAppDesigner(IntPtr mainWindow)
        {
            NativeMethods.GetWindowThreadProcessId(mainWindow, out var processId);
            return AppDesignerProcesses.GetValueOrDefault(processId);
        }

        /// <summary>
        /// Context for a command run from an App Designer's main menu. activeEditor stays set
        /// after focus moves to a record, page, etc., so it only counts here if it is in the
        /// document that App Designer has in front.
        /// </summary>
        private CommandContext? CreateMenuContext(IntPtr mainWindow, IntPtr mdiChild)
        {
            var process = FindAppDesigner(mainWindow);
            if (process == null) return null;

            bool editorInFront = mdiChild != IntPtr.Zero && activeEditor != null
                && NativeMethods.IsChild(mdiChild, activeEditor.hWnd);

            return CreateCommandContext() with
            {
                ActiveAppDesigner = process,
                MainWindowHandle = process.MainWindowHandle,
                ActiveEditor = editorInFront ? activeEditor : null
            };
        }

        private void RunMenuCommand(int id, IntPtr mainWindow, IntPtr mdiChild)
        {
            var action = appDesignerMenu.Find(id);
            if (action == null || CreateMenuContext(mainWindow, mdiChild) is not CommandContext context)
            {
                Debug.Log($"Ignored menu command 0x{id:X} from window 0x{mainWindow.ToInt64():X}: outdated menu or untracked App Designer");
                return;
            }

            // Handlers that go through MainForm work on the active App Designer
            activeAppDesigner = context.ActiveAppDesigner;
            try
            {
                action.Execute(context);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error running menu command");
                ShowAppDesignerMessage(context.MainWindowHandle, $"Error executing command: {ex.Message}", "Command Error");
            }
        }

        private static void ShowAppDesignerMessage(IntPtr mainHandle, string message, string title)
        {
            Task.Delay(100).ContinueWith(_ =>
            {
                var handleWrapper = new WindowWrapper(mainHandle);
                new MessageBoxDialog(message, title, MessageBoxButtons.OK, mainHandle).ShowDialog(handleWrapper);
            });
        }

        private void ShowAppRefinerWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        /// <summary>
        /// Rebuilds the palette's command list and the App Designer menus. Runs after shortcuts
        /// are registered, because both show the shortcut each command actually got.
        /// </summary>
        private void RefreshCommandSurfaces()
        {
            RegisterCommands(commandManager);

            if (commandManager == null || refactorManager == null) return;
            appDesignerMenu.Rebuild(commandManager, refactorManager.AvailableRefactors.ToList(),
                ShowCommandPalette, RunRefactor, ShowAppRefinerWindow);
            foreach (var process in AppDesignerProcesses.Values)
            {
                appDesignerMenu.SendContents(process.MainWindowHandle, Handle);
            }
        }

        private void RunRefactor(RefactorInfo refactorInfo, ScintillaEditor editor)
        {
            var mainHandle = editor.AppDesignerProcess.MainWindowHandle;
            try
            {
                if (Activator.CreateInstance(refactorInfo.RefactorType, [editor]) is BaseRefactor refactor)
                {
                    refactorManager?.ExecuteRefactor(refactor, editor);
                }
                else
                {
                    Debug.LogError($"Failed to create instance of refactor: {refactorInfo.RefactorType.FullName}");
                    ShowAppDesignerMessage(mainHandle, "Error creating refactor instance.", "Refactor Error");
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"Error instantiating or executing refactor: {refactorInfo.RefactorType.FullName}");
                ShowAppDesignerMessage(mainHandle, $"Error running refactor: {ex.Message}", "Refactor Error");
            }
        }

        private static void RunTypeInference(ScintillaEditor editor, ProgramNode program, LanguageExtensions.TypeExtensionManager? extensionManager = null)
        {
            try
            {
                TypeInferenceRunner.Run(program, editor, editor.AppDesignerProcess?.TypeResolver, extensionManager);
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error running type inference for tooltips: {ex.Message}");
            }
        }

        public bool TryFindAndTransformExtension(
            ScintillaEditor editor,
            int position,
            LanguageExtensionType extensionType)
        {
            try
            {
                // Get current document text
                string content = ScintillaManager.GetScintillaText(editor) ?? "";
                while (content[position - 1] == ';')
                {
                    position--;
                }

                if (string.IsNullOrEmpty(content))
                {
                    Debug.Log("No content available for extension transform");
                    return false;
                }

                // Parse and run type inference
                var lexer = new PeopleCodeLexer(content);
                var tokens = lexer.TokenizeAll();
                var parser = new PeopleCodeParser.SelfHosted.PeopleCodeParser(tokens);
                var program = parser.ParseProgram();

                if (program == null)
                {
                    Debug.Log("Failed to parse for extension transform");
                    return false;
                }

                RunTypeInference(editor, program, languageExtensionManager);

                // Run scope annotation visitor to build variable registry
                // We'll annotate the target node after we find it
                VariableRegistry? variableRegistry = null;
                AstNode? targetNode = null;

                // Find the appropriate node at cursor position
                if (extensionType == LanguageExtensionType.Property)
                {
                    // Find MemberAccessNode containing the position
                    var memberAccessNode = program.FindNodes(n =>
                        n is MemberAccessNode &&
                        n.SourceSpan.ContainsPosition(position)
                    ).OfType<MemberAccessNode>().FirstOrDefault();

                    if (memberAccessNode != null)
                    {
                        var targetExprNode = memberAccessNode.Target;
                        var memberName = memberAccessNode.MemberName;
                        var targetType = targetExprNode.GetInferredType();

                        if (targetType != null && TypeExtensionManager != null)
                        {
                            var extensions = TypeExtensionManager.GetExtensionsForTypeAndName(
                                targetType, memberName, LanguageExtensionType.Property);

                            if (extensions.Count > 0)
                            {
                                var transform = extensions[0];

                                // Get the matched type from the extension
                                if (transform.ParentExtension == null) return false;
                                TypeInfo matchedType = transform.ParentExtension.TargetType;

                                // Run scope annotation visitor for this specific node
                                targetNode = memberAccessNode;
                                var scopeVisitor = new ScopeAnnotationVisitor(targetNode);
                                program.Accept(scopeVisitor);
                                variableRegistry = scopeVisitor.VariableRegistry;

                                Debug.Log($"Executing property extension transform: {transform.GetName()}");
                                transform.TransformAction(editor, memberAccessNode, matchedType, variableRegistry);
                                TooltipManager.IgnoreNextCallTip = true;

                                Task.Delay(500).ContinueWith(_ => TooltipManager.IgnoreNextCallTip = false);

                                TooltipManager.HideTooltip(editor);

                                return true;
                            }
                        }
                    }
                }
                else // Method extension
                {
                    // Find FunctionCallNode with MemberAccess function
                    var functionCallNode = program.FindNodes(n =>
                        n is FunctionCallNode &&
                        n.SourceSpan.ContainsPosition(position)
                    ).OfType<FunctionCallNode>()
                     .FirstOrDefault(fc => fc.Function is MemberAccessNode);

                    if (functionCallNode?.Function is MemberAccessNode memberAccess)
                    {
                        var targetExprNode = memberAccess.Target;
                        var methodName = memberAccess.MemberName;
                        var targetType = targetExprNode.GetInferredType();

                        if (targetType != null && TypeExtensionManager != null)
                        {
                            var extensions = TypeExtensionManager.GetExtensionsForTypeAndName(
                                targetType, methodName, LanguageExtensionType.Method);

                            if (extensions.Count > 0)
                            {
                                var transform = extensions[0];

                                // Get the matched type from the extension
                                if (transform.ParentExtension == null) return false;
                                TypeInfo matchedType = transform.ParentExtension.TargetType;

                                // Run scope annotation visitor for this specific node
                                targetNode = functionCallNode;
                                var scopeVisitor = new ScopeAnnotationVisitor(targetNode);
                                program.Accept(scopeVisitor);
                                variableRegistry = scopeVisitor.VariableRegistry;

                                Debug.Log($"Executing method extension transform: {transform.GetName()}");
                                transform.TransformAction(editor, functionCallNode, matchedType, variableRegistry);
                                return true;
                            }
                        }
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error in TryFindAndTransformExtension");
                return false;
            }
        }

        private void UpdateSavedFoldsForEditor(ScintillaEditor? editor)
        {
            if (editor == null || !editor.IsValid()) return;

            // Always replace in-memory paths — including with an empty list when the user
            // has expanded everything. Previously we only wrote when Count > 0, so expanding
            // all folds left stale collapsed paths that were re-applied after save (issue #76).
            var collapsedFoldPaths = FoldingManager.GetCollapsedFoldPathsDirectly(editor);
            editor.CollapsedFoldPaths = collapsedFoldPaths;
            FoldingManager.PrintCollapsedFoldPathsDebug(collapsedFoldPaths);

            // SQLite persistence is optional; in-session restore across App Designer's
            // wholesale text replace on save always uses CollapsedFoldPaths.
            if (chkRememberFolds.Checked)
            {
                FoldingManager.UpdatePersistedFolds(editor);
            }
        }

        public void ShowOutlineCommand()
        {
            if (activeEditor == null) return;

            try
            {
                // Parse the content using the parser
                var definitions = CollectOutlineDefinitions();

                if (definitions.Count == 0)
                {
                    Debug.Log("No definitions found in the file");
                    return;
                }

                // Create and show the definition selection dialog
                IntPtr mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;

                ShowOutlineDialog(definitions, mainHandle);

            }
            catch (Exception ex)
            {
                Debug.LogError($"Error in GoToDefinitionCommand: {ex.Message}");
            }
        }

        /// <summary>
        /// Shows the definition selection dialog
        /// </summary>
        private void ShowOutlineDialog(List<OutlineItem> definitions, IntPtr mainHandle)
        {
            var handleWrapper = new WindowWrapper(mainHandle);
            var dialog = new OutlineDialog(definitions, mainHandle);

            DialogResult result = dialog.ShowDialog(handleWrapper);

            if (result == DialogResult.OK)
            {
                OutlineItem? selectedDefinition = dialog.SelectedDefinition;
                if (activeEditor != null && selectedDefinition != null)
                {
                    // Navigate to the selected definition
                    ScintillaManager.SetCursorPosition(activeEditor, selectedDefinition.Position);

                    /* Get line from position and make that line the first visible line */
                    var lineNumber = ScintillaManager.GetLineFromPosition(activeEditor, selectedDefinition.Position);
                    ScintillaManager.SetFirstVisibleLine(activeEditor, lineNumber);
                    var startIndex = ScintillaManager.GetLineStartIndex(activeEditor, lineNumber);
                    var length = ScintillaManager.GetLineLength(activeEditor, lineNumber);
                    ScintillaManager.SetSelection(activeEditor, startIndex, startIndex + length);

                }
            }
        }

        /// <summary>
        /// Collects all definitions from the editor using the ANTLR parser
        /// </summary>
        /// <param name="editor">The editor to collect definitions from</param>
        /// <returns>A list of code definitions</returns>
        private List<OutlineItem> CollectOutlineDefinitions()
        {
            if (activeEditor == null) return [];

            // Use the parse tree from the editor if available, otherwise parse it now
            var program = activeEditor.GetParsedProgram();

            // Create and run the visitor to collect definitions
            var visitor = new OutlineVisitor();
            program?.Accept(visitor);

            return visitor.Definitions ?? [];
        }

        /// <summary>
        /// F12 Go to Definition - Context-sensitive navigation to symbol definition at cursor position
        /// </summary>
        public void GoToDefinitionCommand()
        {
            if (activeEditor == null) return;

            try
            {
                // Get current cursor position
                int cursorPosition = ScintillaManager.GetCursorPosition(activeEditor);
                Debug.Log($"F12 Go to Definition at cursor position: {cursorPosition}");

                // Parse the content to get AST
                var program = activeEditor.GetParsedProgram();
                if (program == null)
                {
                    Debug.Log("Failed to parse program for go to definition");

                    // Show error message
                    IntPtr mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
                    var handleWrapper = new WindowWrapper(mainHandle);
                    Task.Delay(100).ContinueWith(_ =>
                    {
                        new MessageBoxDialog(
                            "Unable to parse the current file for go to definition.",
                            "Go to Definition",
                            MessageBoxButtons.OK,
                            mainHandle
                        ).ShowDialog(handleWrapper);
                    });
                    return;
                }

                // Use new scope-aware resolver with optional database support
                var goToVisitor = new GoToDefinitionVisitor(program, cursorPosition, activeEditor.DataManager,
                    activeEditor.AppDesignerProcess?.TypeResolver);

                goToVisitor.VisitProgram(program);

                var result = goToVisitor.Result;

                if (result == null)
                {
                    string errorMsg = "Unable to determine symbol at cursor position";
                    Debug.Log($"Definition resolution failed");

                    // Show error message
                    IntPtr mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
                    var handleWrapper = new WindowWrapper(mainHandle);
                    Task.Delay(100).ContinueWith(_ =>
                    {
                        new MessageBoxDialog(
                            errorMsg,
                            "Go to Definition",
                            MessageBoxButtons.OK,
                            mainHandle
                        ).ShowDialog(handleWrapper);
                    });
                    return;
                }

                // BEFORE navigating, capture current location for navigation history
                // Only capture if we found a valid navigation target
                if ((result.TargetProgram != null || result.SourceSpan != null) && activeEditor.AppDesignerProcess != null)
                {
                    // Try to parse current editor caption to OpenTarget
                    var currentOpenTarget = OpenTargetBuilder.CreateFromCaption(activeEditor.Caption);
                    if (currentOpenTarget != null)
                    {
                        // Get current selection or cursor position
                        var (_, selectionStart, selectionEnd) = ScintillaManager.GetSelectedText(activeEditor);

                        // If no selection, use cursor position for both start and end
                        if (selectionStart == selectionEnd)
                        {
                            selectionStart = cursorPosition;
                            selectionEnd = cursorPosition;
                        }

                        var currentSourceSpan = new SourceSpan(
                            new SourcePosition(selectionStart),
                            new SourcePosition(selectionEnd)
                        );

                        // Get current first visible line for scroll restoration
                        int firstVisibleLine = ScintillaManager.GetFirstVisibleLine(activeEditor);

                        // Create navigation history entry
                        var historyEntry = new NavigationHistoryEntry(
                            currentOpenTarget,
                            currentSourceSpan,
                            firstVisibleLine,
                            activeEditor.hWnd
                        );

                        // Push to navigation history (this will prune forward history)
                        activeEditor.AppDesignerProcess.PushNavigationLocation(historyEntry);
                        Debug.Log($"Pushed current location to navigation history: {currentOpenTarget.Name}");
                    }
                    else
                    {
                        Debug.Log("Warning: Could not parse current editor caption to OpenTarget for navigation history");
                    }
                }

                IntPtr mainWindowHandle = activeEditor.AppDesignerProcess.MainWindowHandle;

                // Handle cross-program navigation (base class)
                if (result.TargetProgram != null)
                {
                    activeEditor.AppDesignerProcess.PendingSelection = result.SourceSpan;
                    if (result.SourceSpan != null)
                    {
                        activeEditor.AppDesignerProcess.SetOpenTarget(BuildOpenTargetString(result.TargetProgram, result.SourceSpan));
                    }
                    return;
                }

                // Handle in-file navigation
                if (result.SourceSpan != null)
                {
                    int position = result.SourceSpan.Value.Start.ByteIndex;

                    // Navigate to variable declaration
                    ScintillaManager.SetCursorPosition(activeEditor, position);
                    ScintillaManager.SetSelection(activeEditor, result.SourceSpan.Value.Start.ByteIndex, result.SourceSpan.Value.End.ByteIndex);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error in GoToDefinitionCommand: {ex.Message}");
                Debug.LogException(ex, "GoToDefinitionCommand exception");
            }
        }

        /// <summary>
        /// Navigate backward in navigation history (Alt+Left)
        /// </summary>
        public void NavigateBackwardCommand()
        {
            if (activeEditor == null || activeAppDesigner == null) return;

            try
            {
                // If we're at a location beyond the stack, save it first so we can navigate forward later
                if (activeAppDesigner.NavigationHistoryIndex == activeAppDesigner.NavigationHistory.Count)
                {
                    var currentOpenTarget = OpenTargetBuilder.CreateFromCaption(activeEditor.Caption);
                    if (currentOpenTarget != null)
                    {
                        int cursorPosition = ScintillaManager.GetCursorPosition(activeEditor);
                        var (_, selectionStart, selectionEnd) = ScintillaManager.GetSelectedText(activeEditor);
                        if (selectionStart == selectionEnd)
                        {
                            selectionStart = selectionEnd = cursorPosition;
                        }
                        var currentSourceSpan = new SourceSpan(
                            new SourcePosition(selectionStart),
                            new SourcePosition(selectionEnd)
                        );
                        int firstVisibleLine = ScintillaManager.GetFirstVisibleLine(activeEditor);
                        var currentEntry = new NavigationHistoryEntry(
                            currentOpenTarget,
                            currentSourceSpan,
                            firstVisibleLine,
                            activeEditor.hWnd
                        );
                        activeAppDesigner.NavigationHistory.Add(currentEntry);
                        Debug.Log($"Saved current location before navigating back: {currentOpenTarget.Name}");
                    }
                }

                // Check if we can navigate backward
                if (!activeAppDesigner.CanNavigateBackward())
                {
                    Debug.Log("Cannot navigate backward - at beginning of history");
                    return;
                }

                // Get the previous location from history
                var entry = activeAppDesigner.NavigateBackward();
                if (entry == null)
                {
                    Debug.Log("NavigateBackward returned null");
                    return;
                }

                // Validate editor handle is still valid
                if (!WinApi.IsWindow(entry.EditorHandle))
                {
                    Debug.Log($"Navigation history entry has invalid editor handle: {entry.EditorHandle:X}");
                    // Try navigating again (skip invalid entries)
                    NavigateBackwardCommand();
                    return;
                }

                Debug.Log($"Navigating backward to: {entry.OpenTarget.Name}");

                // Check if we need to navigate to a different file or within same file
                bool isSameEditor = entry.EditorHandle == activeEditor.hWnd;

                if (isSameEditor)
                {
                    // Same file - just restore position and scroll
                    ScintillaManager.SetCursorPosition(activeEditor, entry.SourceSpan.Start.ByteIndex);
                    ScintillaManager.SetSelection(activeEditor, entry.SourceSpan.Start.ByteIndex, entry.SourceSpan.End.ByteIndex);
                    ScintillaManager.SetFirstVisibleLine(activeEditor, entry.FirstVisibleLine);
                }
                else
                {
                    // Different file - use SetOpenTarget with PendingSelection
                    activeAppDesigner.PendingSelection = entry.SourceSpan;
                    string openTargetString = BuildOpenTargetString(entry.OpenTarget);
                    activeAppDesigner.SetOpenTarget(openTargetString);

                    // Store first visible line for restoration after window opens
                    // TODO: May need to store this in PendingSelection or a separate field
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error in NavigateBackwardCommand: {ex.Message}");
                Debug.LogException(ex, "NavigateBackwardCommand exception");
            }
        }

        /// <summary>
        /// Navigate forward in navigation history (Alt+Right)
        /// </summary>
        public void NavigateForwardCommand()
        {
            if (activeEditor == null || activeAppDesigner == null) return;

            try
            {
                // Check if we can navigate forward
                if (!activeAppDesigner.CanNavigateForward())
                {
                    Debug.Log("Cannot navigate forward - at end of history");
                    return;
                }

                // Get the next location from history
                var entry = activeAppDesigner.NavigateForward();
                if (entry == null)
                {
                    Debug.Log("NavigateForward returned null");
                    return;
                }

                // Validate editor handle is still valid
                if (!WinApi.IsWindow(entry.EditorHandle))
                {
                    Debug.Log($"Navigation history entry has invalid editor handle: {entry.EditorHandle:X}");
                    // Try navigating again (skip invalid entries)
                    NavigateForwardCommand();
                    return;
                }

                Debug.Log($"Navigating forward to: {entry.OpenTarget.Name}");

                // Check if we need to navigate to a different file or within same file
                bool isSameEditor = entry.EditorHandle == activeEditor.hWnd;

                if (isSameEditor)
                {
                    // Same file - just restore position and scroll
                    ScintillaManager.SetCursorPosition(activeEditor, entry.SourceSpan.Start.ByteIndex);
                    ScintillaManager.SetSelection(activeEditor, entry.SourceSpan.Start.ByteIndex, entry.SourceSpan.End.ByteIndex);
                    ScintillaManager.SetFirstVisibleLine(activeEditor, entry.FirstVisibleLine);
                }
                else
                {
                    // Different file - use SetOpenTarget with PendingSelection
                    activeAppDesigner.PendingSelection = entry.SourceSpan;
                    string openTargetString = BuildOpenTargetString(entry.OpenTarget);
                    activeAppDesigner.SetOpenTarget(openTargetString);

                    // Store first visible line for restoration after window opens
                    // TODO: May need to store this in PendingSelection or a separate field
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error in NavigateForwardCommand: {ex.Message}");
                Debug.LogException(ex, "NavigateForwardCommand exception");
            }
        }

        /// <summary>
        /// Generates a type error report for GitHub submission
        /// </summary>
        public void GenerateTypeErrorReportCommand()
        {
            if (activeEditor == null) return;

            try
            {
                // Create reporter and generate report
                var reporter = new TypeErrorReporter();
                var report = reporter.GenerateReport(activeEditor, languageExtensionManager);

                if (report == null)
                {
                    // No errors found at cursor position
                    var mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
                    var handleWrapperNoError = new WindowWrapper(mainHandle);

                    Task.Delay(100).ContinueWith(_ =>
                    {
                        new MessageBoxDialog(
                            "No type errors found at the current cursor position.",
                            "No Errors Found",
                            MessageBoxButtons.OK,
                            mainHandle).ShowDialog(handleWrapperNoError);
                    });
                    return;
                }

                // Show report dialog
                var ownerHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
                var handleWrapper = new WindowWrapper(ownerHandle);
                var dialog = new TypeErrorReportDialog(report, ownerHandle);
                dialog.ShowDialog(handleWrapper);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error generating type error report");

                var mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
                var handleWrapperError = new WindowWrapper(mainHandle);

                Task.Delay(100).ContinueWith(_ =>
                {
                    new MessageBoxDialog(
                        $"Error generating type error report: {ex.Message}",
                        "Error",
                        MessageBoxButtons.OK,
                        mainHandle).ShowDialog(handleWrapperError);
                });
            }
        }

        internal void ApplyTemplateCommand()
        {
            /* only work if there's an active editor */
            if (activeEditor == null) return;

            // Get all available templates
            var templates = Template.GetAvailableTemplates();

            if (templates.Count == 0)
            {
                MessageBox.Show("No templates found.", "No Templates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var mainHandle = activeEditor.AppDesignerProcess.MainWindowHandle;
            var handleWrapper = new WindowWrapper(mainHandle);

            // Show template selection dialog
            using var templateDialog = new TemplateSelectionDialog(templates, mainHandle);
            if (templateDialog.ShowDialog(handleWrapper) != DialogResult.OK || templateDialog.SelectedTemplate == null)
            {
                return;
            }

            // Check for replacement warning only if it's not insert mode
            if (!templateDialog.SelectedTemplate.IsInsertMode && !string.IsNullOrWhiteSpace(ScintillaManager.GetScintillaText(activeEditor)))
            {
                using var confirmDialog = new TemplateConfirmationDialog(
                    "Applying a template will replace all content in the current editor. Do you want to continue?",
                    mainHandle);

                if (confirmDialog.ShowDialog(handleWrapper) != DialogResult.Yes)
                {
                    return;
                }
            }

            var selectedTemplate = templateDialog.SelectedTemplate;
            templateManager.ActiveTemplate = selectedTemplate;
            templateManager.PromptForInputs(mainHandle, handleWrapper);
            templateManager.ApplyActiveTemplateToEditor(activeEditor);
        }

        private void btnDebugLog_Click(object sender, EventArgs e)
        {


            Debug.Log("Displaying debug dialog...");
            Debug.ShowDebugDialog(Handle);
            //Debug.ShowIndicatorPanel(Handle, this);
        }


        private static string FormatPrefixText(ScintillaEditor activeEditor, List<EventMapItem> overrideItems, List<EventMapItem> preItems, bool showClassText)
        {
            StringBuilder sb = new();
            sb.Append("Event Mapping Information:\n");
            /* Handle override items */
            var groups = overrideItems.GroupBy(i => i.ContentReference);
            foreach (var g in groups)
            {
                var cref = g.Key;
                var item = g.First();
                var pageComponentNote = string.Empty;
                var padding = "";
                sb.Append($"Content Reference: {cref}\n");
                padding = "   ";
                if (activeEditor.EventMapInfo?.Type == EventMapType.Page)
                {
                    pageComponentNote = $"When viewed on Component: {item.Component}.{item.Segment}";
                    padding = padding + "   ";
                }
                sb.Append($"{padding}WARNING:{pageComponentNote} This code is currently being overriden by an event mapped class.\nClass: {item.PackageRoot}:{item.PackagePath}:{item.ClassName}\n");
            }


            /* Handle Pre sequence items */
            groups = preItems.GroupBy(i => i.ContentReference);
            foreach (var g in groups)
            {
                var cref = g.Key;
                var pageComponentNote = string.Empty;
                var padding = "";
                sb.Append($"Content Reference: {cref}\n");
                padding = "   ";
                foreach (var item in g)
                {
                    if (activeEditor.EventMapInfo?.Type == EventMapType.Page)
                    {
                        pageComponentNote = $"When viewed on Component: {item.Component}.{item.Segment}";
                        padding = padding + "   ";
                    }
                    if (showClassText && activeEditor.EventMapInfo?.Type != EventMapType.Page)
                    {
                        sb.Append($"{padding}/****************************************************************************************\n");
                        sb.Append($"{padding}/* Sequence: {item.SeqNumber}) {pageComponentNote} Event Mapped Pre Class: {item.PackageRoot}:{item.PackagePath}:{item.ClassName} */\n");
                        sb.Append($"{padding}****************************************************************************************/\n");
                        sb.Append(GetClassTextWithPadding(activeEditor, item, padding + "   "));
                        sb.Append('\n');
                    }
                    else
                    {
                        sb.Append($"{padding}(Sequence: {item.SeqNumber}){pageComponentNote} Event Mapped Pre Class: {item.PackageRoot}:{item.PackagePath}:{item.ClassName}\n");
                    }
                }
            }

            return sb.ToString();
        }

        private static string FormatPostfixText(ScintillaEditor activeEditor, List<EventMapItem> postItems, bool showClassText)
        {
            StringBuilder sb = new();
            sb.Append("Event Mapping Information:\n");
            /* Handle Pre sequence items */
            var groups = postItems.GroupBy(i => i.ContentReference);
            foreach (var g in groups)
            {
                var cref = g.Key;
                var pageComponentNote = string.Empty;
                var padding = "";
                sb.Append($"Content Reference: {cref}\n");
                padding = "   ";
                foreach (var item in g)
                {
                    if (activeEditor.EventMapInfo?.Type == EventMapType.Page)
                    {
                        pageComponentNote = $"When viewed on Component: {item.Component}.{item.Segment}";
                        padding = padding + "   ";
                    }
                    if (showClassText && activeEditor.EventMapInfo?.Type != EventMapType.Page)
                    {
                        sb.Append($"{padding}/****************************************************************************************\n");
                        sb.Append($"{padding}/* Sequence: {item.SeqNumber}) {pageComponentNote} Event Mapped Post Class: {item.PackageRoot}:{item.PackagePath}:{item.ClassName} */\n");
                        sb.Append($"{padding}****************************************************************************************/\n");
                        sb.Append(GetClassTextWithPadding(activeEditor, item, padding + "   "));
                        sb.Append('\n');
                    }
                    else
                    {
                        sb.Append($"{padding}(Sequence: {item.SeqNumber}){pageComponentNote} Event Mapped Post Class: {item.PackageRoot}:{item.PackagePath}:{item.ClassName}\n");
                    }
                }
            }

            return sb.ToString();
        }

        private static string GetClassTextWithPadding(ScintillaEditor editor, EventMapItem item, string padding)
        {
            var source = editor.DataManager?.GetAppClassSourceByPath($"{item.PackageRoot}:{item.PackagePath}:{item.ClassName}") ?? "/* <Source not found> */";

            var lines = source.Split('\n');
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                sb.Append($"{padding}{line}\n");
            }
            return sb.ToString();
        }


        private void ProcessEventMapping()
        {
            if (activeEditor == null || activeEditor.DataManager == null) return;
            var editorCleanState = ScintillaManager.IsEditorClean(activeEditor);
            Debug.Log($"Editor clean state: {editorCleanState}");
            var checkForEventMapping = chkEventMapping.Checked;
            var checkForEventMapXrefs = chkEventMapXrefs.Checked;
            Debug.Log($"Event map info: {activeEditor.EventMapInfo}");

            activeEditor.EventMapAnnotations.Clear();

            string? preText = null;
            string? postText = null;
            string? xrefText = null;

            if (checkForEventMapping && activeEditor.EventMapInfo != null)
            {
                var showClassText = optClassText.Checked;
                Debug.Log($"Show class text: {showClassText}");

                var items = activeEditor.DataManager.GetEventMapItems(activeEditor.EventMapInfo);

                Debug.Log($"EventMap items: {items.Count}");

                var preItems = items.Where(i => i.Sequence == EventMapSequence.Pre).OrderBy(i => i.SeqNumber).ToList();
                var postItems = items.Where(i => i.Sequence == EventMapSequence.Post).OrderBy(i => i.SeqNumber).ToList();
                var overrideItems = items.Where(i => i.Sequence == EventMapSequence.Replace).OrderBy(i => i.SeqNumber).ToList();

                Debug.Log($"Pre items: {preItems.Count}, Post items: {postItems.Count}, Override items: {overrideItems.Count}");

                if (overrideItems.Count + preItems.Count > 0)
                {
                    preText = FormatPrefixText(activeEditor, overrideItems, preItems, showClassText);
                }

                if (postItems.Count > 0)
                {
                    postText = FormatPostfixText(activeEditor, postItems, showClassText);
                }
            }

            if (checkForEventMapXrefs && activeEditor.ClassPath != string.Empty)
            {
                var xrefs = activeEditor.DataManager.GetEventMapXrefs(activeEditor.ClassPath);
                var groups = xrefs.GroupBy(x => x.ContentReference);

                if (xrefs.Count > 0)
                {
                    StringBuilder sb = new();
                    sb.Append("Event Mapping Xrefs:\n");

                    foreach (var g in groups)
                    {
                        sb.Append($"Content Reference: {g.Key}\n");
                        foreach (var xref in g)
                        {
                            sb.Append($"  {xref}\n");
                        }
                    }

                    xrefText = sb.ToString();
                }
            }

            // Top annotations in final display order: xrefs above the pre/override block.
            List<string> topTexts = new();
            if (xrefText != null) topTexts.Add(xrefText);
            if (preText != null) topTexts.Add(preText);

            if (topTexts.Count > 0 || postText != null)
            {
                Debug.Log("Inserting event mapping information...");
            }

            // Insert one blank host line per top annotation, then annotate those lines.
            // Cache each annotation on the editor: the insertions themselves mark content
            // dirty, and the follow-up content-change pass clears all annotations before
            // re-applying the cached ones (see CheckForContentChanges).
            for (var i = 0; i < topTexts.Count; i++)
            {
                ScintillaManager.InsertTextAtLocation(activeEditor, 0, "\n");
            }
            for (var i = 0; i < topTexts.Count; i++)
            {
                ScintillaManager.SetAnnotation(activeEditor, i, topTexts[i], AnnotationStyle.Gray);
                activeEditor.EventMapAnnotations.Add(new EventMapAnnotation(i, topTexts[i], IsBottomAnchored: false));
            }

            if (postText != null)
            {
                var lineCount = ScintillaManager.GetLineCount(activeEditor);
                ScintillaManager.SetAnnotation(activeEditor, lineCount - 1, postText, AnnotationStyle.Gray);
                activeEditor.EventMapAnnotations.Add(new EventMapAnnotation(lineCount - 1, postText, IsBottomAnchored: true));
            }

            if (editorCleanState)
            {
                Debug.Log("Resetting save point");
                ScintillaManager.SetSavePoint(activeEditor, true);
            }
        }

        // Handle a newly detected editor
        private void ProcessNewEditor(ScintillaEditor editor)
        {
            if (editor == null) return;

            if (!editor.IsValid())
            {
                editor.Cleanup();
                return;
            }

            EnableUIActions();

            int SCMOD_SHIFT = 1;
            int SCK_DOWN = 300;
            int SCK_UP = 301;
            int SCI_LINEUPEXTEND = 2303;
            int SCI_LINEDOWNEXTEND = 2301;
            int SCI_ASSIGNCMDKEY = 2070;
            WinApi.SendMessage(editor.hWnd, SCI_ASSIGNCMDKEY, SCK_UP + (SCMOD_SHIFT << 16), SCI_LINEUPEXTEND);
            WinApi.SendMessage(editor.hWnd, SCI_ASSIGNCMDKEY, SCK_DOWN + (SCMOD_SHIFT << 16), SCI_LINEDOWNEXTEND);

            // If "only PPC" is checked and the editor is not PPC, skip
            if (chkOnlyPPC.Checked && editor.Type != EditorType.PeopleCode)
            {
                return;
            }

            /* If promptForDB is set, lets check if we have a datamanger already? if not, prompt for a db connection */
            if (chkPromptForDB.Checked && editor.DataManager == null && !editor.AppDesignerProcess.HasAutoPromptedForDB)
            {
                // ConnectToDB assigns the DataManager to every editor of the process on success
                ConnectToDB(editor.AppDesignerProcess);
            }
            Debug.Log($"Event mapping flags: {chkEventMapping.Checked}, {chkEventMapXrefs.Checked}");
            if (editor.DataManager != null && (chkEventMapping.Checked || chkEventMapXrefs.Checked))
            {
                Debug.Log($"Processing event mapping for editor: {editor.RelativePath}");
                ProcessEventMapping();
            }

        }


        /// <summary>
        /// Prompts the auto-connect DB dialog for the given App Designer process, but only
        /// when that App Designer is actually the foreground application. The dialog is
        /// modal and owned by the App Designer main window — prompting while it is in the
        /// background (e.g. during startup enumeration while AppRefiner itself is
        /// foreground) opens an invisible dialog the user has to hunt down, and blocks
        /// AppRefiner's UI thread while they do.
        /// </summary>
        /// <param name="process">The App Designer process to offer a connection for</param>
        /// <summary>
        /// An App Designer may have come to the foreground: offer the DB connection prompt, then
        /// let project recovery start watching it and offer any recoverable changes.
        /// </summary>
        private void OnAppDesignerForeground(AppDesignerProcess? process)
        {
            if (process == null) return;
            MaybePromptForDbConnection(process);
            MaybeRunProjectRecovery(process);
        }

        private void MaybeRunProjectRecovery(AppDesignerProcess process)
        {
            if (!projectRecovery.Enabled) return;
            if (string.IsNullOrEmpty(process.DBName)) RefreshDbNameFromCaption(process);

            // Recovery offers are dialogs owned by App Designer: only while it's in front.
            WinApi.GetWindowThreadProcessId(WinApi.GetForegroundWindow(), out uint foregroundPid);
            if (foregroundPid != process.ProcessId) return;

            try
            {
                projectRecovery.OnActivated(process);
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: activation failed for process {process.ProcessId}: {ex.Message}");
            }
        }

        private void ProjectRecovery_CheckedChanged(object? sender, EventArgs e)
        {
            Settings.Default.ProjectRecoveryEnabled = chkProjectRecovery.Checked;
            Settings.Default.Save();
            projectRecovery.SetEnabled(chkProjectRecovery.Checked);
            if (chkProjectRecovery.Checked && activeAppDesigner != null) MaybeRunProjectRecovery(activeAppDesigner);
        }

        private void LoadCodeAssistSettings()
        {
            cboCodeAssistAgent.Items.Clear();
            foreach (var (_, name) in AppRefiner.CodeAssist.AgentLauncher.Choices) cboCodeAssistAgent.Items.Add(name);
            var agent = AppRefiner.CodeAssist.AgentLauncher.FromSettings();
            int index = AppRefiner.CodeAssist.AgentLauncher.Choices.ToList().FindIndex(c => c.Agent == agent);
            cboCodeAssistAgent.SelectedIndex = Math.Max(0, index);
            txtCodeAssistCommand.Text = Settings.Default.CodeAssistCustomCommand;
            txtCodeAssistCommand.Enabled = agent == AppRefiner.CodeAssist.CodingAgent.Custom;
            chkCodeAssistReferences.Checked = Settings.Default.CodeAssistLoadReferences;
            chkCodeAssistMcp.Checked = Settings.Default.CodeAssistMcp;
        }

        private void CodeAssistReferences_CheckedChanged(object? sender, EventArgs e)
        {
            if (Settings.Default.CodeAssistLoadReferences == chkCodeAssistReferences.Checked) return;
            Settings.Default.CodeAssistLoadReferences = chkCodeAssistReferences.Checked;
            Settings.Default.Save();
        }

        private void CodeAssistMcp_CheckedChanged(object? sender, EventArgs e)
        {
            if (Settings.Default.CodeAssistMcp == chkCodeAssistMcp.Checked) return;
            Settings.Default.CodeAssistMcp = chkCodeAssistMcp.Checked;
            Settings.Default.Save();
        }

        private void CodeAssistAgent_SelectedIndexChanged(object? sender, EventArgs e)
        {
            int index = cboCodeAssistAgent.SelectedIndex;
            if (index < 0 || index >= AppRefiner.CodeAssist.AgentLauncher.Choices.Count) return;
            var agent = AppRefiner.CodeAssist.AgentLauncher.Choices[index].Agent;
            txtCodeAssistCommand.Enabled = agent == AppRefiner.CodeAssist.CodingAgent.Custom;
            if (Settings.Default.CodeAssistAgent == agent.ToString()) return;
            Settings.Default.CodeAssistAgent = agent.ToString();
            Settings.Default.Save();
        }

        private void CodeAssistCommand_Leave(object? sender, EventArgs e)
        {
            string command = txtCodeAssistCommand.Text.Trim();
            if (Settings.Default.CodeAssistCustomCommand == command) return;
            Settings.Default.CodeAssistCustomCommand = command;
            Settings.Default.Save();
        }

        private void LoadProjectSyncSettings()
        {
            txtProjectSyncFolder.Text = Settings.Default.ProjectSyncDirectory;
            txtProjectSyncPrefix.Text = Settings.Default.ProjectSyncPrefix;
            chkProjectSyncPeopleTools.Checked = Settings.Default.ProjectSyncIncludePeopleTools;
        }

        private void ProjectSyncFolder_Leave(object? sender, EventArgs e)
        {
            string path = txtProjectSyncFolder.Text.Trim().Trim('"');
            if (path.Length > 0 && !Path.IsPathFullyQualified(path))
            {
                txtProjectSyncFolder.Text = Settings.Default.ProjectSyncDirectory;
                new MessageBoxDialog($"'{path}' isn't a full path (e.g. C:\\ProjectSync). The sync folder wasn't changed.",
                    "Project Sync Folder", MessageBoxButtons.OK, Handle).ShowDialog(this);
                return;
            }
            SaveProjectSyncFolder(path);
        }

        private void ProjectSyncBrowse_Click(object? sender, EventArgs e)
        {
            using var folderDialog = new FolderBrowserDialog
            {
                Description = "Folder for project sync and code assist sessions",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
            };
            string current = Settings.Default.ProjectSyncDirectory;
            if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current)) folderDialog.SelectedPath = current;
            if (folderDialog.ShowDialog(this) != DialogResult.OK) return;
            SaveProjectSyncFolder(folderDialog.SelectedPath);
        }

        private void SaveProjectSyncFolder(string path)
        {
            txtProjectSyncFolder.Text = path;
            if (Settings.Default.ProjectSyncDirectory == path) return;
            Settings.Default.ProjectSyncDirectory = path;
            Settings.Default.Save();
            Debug.Log($"ProjectSync: sync folder set to '{path}'");
        }

        private void ProjectSyncPrefix_Leave(object? sender, EventArgs e)
        {
            string prefixes = string.Join(",", AppRefiner.ProjectSync.SyncFilter.ParsePrefixes(txtProjectSyncPrefix.Text)
                .Select(p => p.ToUpperInvariant()));
            txtProjectSyncPrefix.Text = prefixes;
            if (Settings.Default.ProjectSyncPrefix == prefixes) return;
            Settings.Default.ProjectSyncPrefix = prefixes;
            Settings.Default.Save();
            Debug.Log($"ProjectSync: filter now {AppRefiner.ProjectSync.SyncFilter.FromSettings().Describe()}");
        }

        private void ProjectSyncPeopleTools_CheckedChanged(object? sender, EventArgs e)
        {
            if (Settings.Default.ProjectSyncIncludePeopleTools == chkProjectSyncPeopleTools.Checked) return;
            Settings.Default.ProjectSyncIncludePeopleTools = chkProjectSyncPeopleTools.Checked;
            Settings.Default.Save();
            Debug.Log($"ProjectSync: filter now {AppRefiner.ProjectSync.SyncFilter.FromSettings().Describe()}");
        }

        private void ProjectRecoveryDays_ValueChanged(object? sender, EventArgs e)
        {
            int days = (int)numProjectRecoveryDays.Value;
            if (days == Settings.Default.ProjectRecoveryRetentionDays) return;
            Settings.Default.ProjectRecoveryRetentionDays = days;
            Settings.Default.Save();
            projectRecovery.SetRetentionDays(days);
        }

        private void MaybePromptForDbConnection(AppDesignerProcess process)
        {
            if (process == null || process.DataManager != null || process.HasAutoPromptedForDB) return;

            // Caption (and therefore DB name / signed-on state) can change after discovery —
            // e.g. App Designer opened after AppRefiner, then the user signs on.
            RefreshDbNameFromCaption(process);

            if (!chkPromptForDB.Checked) return;

            // DBName is captured from the window title once signed on;
            // if it isn't known yet, a later activation will prompt.
            if (string.IsNullOrEmpty(process.DBName)) return;

            WinApi.GetWindowThreadProcessId(WinApi.GetForegroundWindow(), out uint foregroundPid);
            if (foregroundPid != process.ProcessId)
            {
                Debug.Log($"MaybePromptForDbConnection: process {process.ProcessId} is not foreground, deferring prompt");
                return;
            }

            ConnectToDB(process);
        }

        /// <summary>
        /// Updates <see cref="AppDesignerProcess.DBName"/> from the main window caption
        /// ("Application Designer - &lt;DB&gt; - ...").
        /// </summary>
        private static void RefreshDbNameFromCaption(AppDesignerProcess process)
        {
            if (process == null || process.MainWindowHandle == IntPtr.Zero) return;

            try
            {
                var caption = WindowHelper.GetWindowText(process.MainWindowHandle);
                string[] parts = caption.Split(new[] { " - " }, StringSplitOptions.None);
                if (parts.Length >= 2)
                {
                    process.DBName = parts[1].Trim();
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"RefreshDbNameFromCaption: {ex.Message}");
            }
        }

        private void ConnectToDB(AppDesignerProcess process)
        {
            if (process == null) return;

            // The auto-prompt fires once per process, whatever the outcome — after a
            // deliberate Disconnect DB it must not reopen; connecting again is manual.
            process.HasAutoPromptedForDB = true;

            var mainHandle = process.MainWindowHandle;
            var handleWrapper = new WindowWrapper(mainHandle);

            // Pass the process's DBName and the process itself (the latter backs the
            // "App Designer Proxy" connection type) to the dialog constructor
            DBConnectDialog dialog = new(mainHandle, process.DBName, process);
            dialog.StartPosition = FormStartPosition.CenterParent;
            if (dialog.ShowDialog(handleWrapper) == DialogResult.OK && dialog.DataManager != null)
            {
                ApplyDatabaseConnection(process, dialog.DataManager, dialog.ConnectionDescription, dialog.ToolsVersion, dialog.SettingsKey);
            }
        }

        /// <summary>
        /// Assigns a successful DB connection to a process and all its editors, stamps the
        /// connection metadata for the Instances grid, refreshes DB-dependent features, and
        /// updates the grid. Shared by every connect path (Instances tab, auto-prompt,
        /// command palette).
        /// </summary>
        public void ApplyDatabaseConnection(AppDesignerProcess process, IDataManager manager, string? connectionDescription, string? toolsVersion, string? settingsKey)
        {
            if (process == null || manager == null) return;

            process.DataManager = manager;
            process.ConnectionDescription = connectionDescription;
            process.ToolsVersion = toolsVersion;
            process.ConnectionSettingsKey = settingsKey;

            foreach (var editor in process.Editors.Values)
            {
                editor.DataManager = manager;
            }

            // Force refresh all editors to allow DB-dependent stylers to run
            RefreshAllEditorsAfterDatabaseConnection();
            RefreshInstancesGrid();
        }

        /// <summary>
        /// Disconnects a process's DB connection, clears it from the process and its editors,
        /// clears connection metadata, and refreshes the grid.
        /// </summary>
        public void DisconnectDatabase(AppDesignerProcess process)
        {
            if (process == null || process.DataManager == null) return;

            try
            {
                process.DataManager.Disconnect();
                process.DataManager.Dispose();
            }
            catch (Exception ex)
            {
                Debug.Log($"DisconnectDatabase: error disconnecting process {process.ProcessId}: {ex.Message}");
            }

            process.DataManager = null;
            process.ConnectionDescription = null;
            process.ToolsVersion = null;
            process.ConnectionSettingsKey = null;

            foreach (var editor in process.Editors.Values)
            {
                editor.DataManager = null;
            }

            RefreshInstancesGrid();
        }

        // --- Instances tab ---------------------------------------------------------------

        /// <summary>
        /// Returns the AppDesignerProcess for the currently selected Instances-grid row,
        /// or null if no row is selected. Rows carry their process in Tag.
        /// </summary>
        private AppDesignerProcess? GetSelectedInstance()
        {
            if (dgvInstances.SelectedRows.Count == 0)
                return null;
            return dgvInstances.SelectedRows[0].Tag as AppDesignerProcess;
        }

        /// <summary>
        /// Rebuilds the Instances grid from the tracked processes. Event-driven (no polling):
        /// called on process register/exit, editor add/remove, DB connect/disconnect, active
        /// instance change, and Instances-tab selection. Preserves the selected row by PID.
        /// </summary>
        public void RefreshInstancesGrid()
        {
            if (dgvInstances == null) return;

            // Always marshal to the UI thread — lifecycle events arrive from various contexts
            if (InvokeRequired)
            {
                BeginInvoke((Action)RefreshInstancesGrid);
                return;
            }

            uint? selectedPid = (GetSelectedInstance())?.ProcessId;

            dgvInstances.SuspendLayout();
            dgvInstances.Rows.Clear();

            foreach (var process in AppDesignerProcesses.Values)
            {
                bool isActive = ReferenceEquals(process, activeAppDesigner);
                bool connected = process.DataManager != null;

                // Editors count after pruning dead HWNDs (self-healing backstop)
                var deadHwnds = process.Editors
                    .Where(kvp => !WinApi.IsWindow(kvp.Key))
                    .Select(kvp => kvp.Key)
                    .ToList();
                foreach (var dead in deadHwnds)
                {
                    process.Editors.Remove(dead);
                }

                string connectionText = connected
                    ? (process.ConnectionDescription ?? "Connected")
                    : "Not connected";
                string toolsText = connected ? (process.ToolsVersion ?? "—") : "Needs DB";

                int rowIndex = dgvInstances.Rows.Add(
                    isActive ? "●" : "",
                    process.ProcessId.ToString(),
                    string.IsNullOrEmpty(process.DBName) ? "—" : process.DBName,
                    connectionText,
                    toolsText,
                    process.Editors.Count.ToString(),
                    process.IsEnhancedEditorLoaded() ? "Yes" : "No");

                var row = dgvInstances.Rows[rowIndex];
                row.Tag = process;

                if (selectedPid.HasValue && process.ProcessId == selectedPid.Value)
                {
                    row.Selected = true;
                }
            }

            dgvInstances.ResumeLayout();

            bool anyInstances = dgvInstances.Rows.Count > 0;
            lblNoInstances.Visible = !anyInstances;
            dgvInstances.Visible = anyInstances;

            UpdateInstanceButtonStates();
        }

        /// <summary>
        /// Enables/disables the per-instance action buttons based on the current selection
        /// and its connection state.
        /// </summary>
        private void UpdateInstanceButtonStates()
        {
            var selected = GetSelectedInstance();
            bool hasSelection = selected != null;
            bool connected = selected?.DataManager != null;

            btnInstanceConnect.Enabled = hasSelection && !connected;
            btnInstanceDisconnect.Enabled = hasSelection && connected;
            btnInstanceBringToFront.Enabled = hasSelection;
            btnInstanceRecover.Enabled = hasSelection && !string.IsNullOrEmpty(selected?.DBName);
        }

        private void dgvInstances_SelectionChanged(object? sender, EventArgs e)
        {
            UpdateInstanceButtonStates();
        }

        private void tabControl1_SelectedIndexChanged(object? sender, EventArgs e)
        {
            if (tabControl1.SelectedTab == tabPageInstances)
            {
                RefreshInstancesGrid();
            }
        }

        private void btnInstanceConnect_Click(object? sender, EventArgs e)
        {
            var process = GetSelectedInstance();
            if (process == null || process.DataManager != null) return;

            var handleWrapper = new WindowWrapper(process.MainWindowHandle);
            DBConnectDialog dialog = new(process.MainWindowHandle, process.DBName);
            dialog.StartPosition = FormStartPosition.CenterParent;
            if (dialog.ShowDialog(handleWrapper) == DialogResult.OK && dialog.DataManager != null)
            {
                ApplyDatabaseConnection(process, dialog.DataManager, dialog.ConnectionDescription, dialog.ToolsVersion, dialog.SettingsKey);
            }
        }

        private void btnInstanceDisconnect_Click(object? sender, EventArgs e)
        {
            var process = GetSelectedInstance();
            if (process == null || process.DataManager == null) return;
            DisconnectDatabase(process);
        }

        private void btnInstanceRecover_Click(object? sender, EventArgs e)
        {
            var process = GetSelectedInstance();
            if (process == null || process.MainWindowHandle == IntPtr.Zero) return;
            // The recovery dialogs and the project changes happen in that App Designer.
            WinApi.SetForegroundWindow(process.MainWindowHandle);
            projectRecovery.RecoverOnRequest(process);
        }

        private void btnInstanceBringToFront_Click(object? sender, EventArgs e)
        {
            var process = GetSelectedInstance();
            if (process == null || process.MainWindowHandle == IntPtr.Zero) return;
            WinApi.SetForegroundWindow(process.MainWindowHandle); // best-effort; focus-stealing rules may block
        }

        /// <summary>
        /// Saves the content of the editor to the Snapshot database
        /// </summary>
        /// <param name="editor">The editor to save content from</param>
        private void SaveSnapshot(ScintillaEditor editor)
        {
            if (editor == null || string.IsNullOrEmpty(editor.RelativePath))
            {
                return;
            }

            try
            {
                // Get content from editor
                string? content = ScintillaManager.GetScintillaText(editor);
                if (string.IsNullOrEmpty(content))
                {
                    Debug.Log($"No content to save for editor: {editor.hWnd:X}");
                    return;
                }

                // Save and commit the content
                snapshotManager?.SaveEditorSnapshot(editor, content);
            }
            catch (Exception ex)
            {
                Debug.Log($"Error saving to snapshot database: {ex.Message}");
            }
        }

        // Add this new method to process the savepoint after debouncing
        private void ProcessSavepoint(object? _)
        {
            ScintillaEditor? editorToSave = null;

            lock (savepointLock)
            {
                // If there's no pending editor, just return
                if (pendingSaveEditor == null)
                    return;

                // Get the editor to save
                editorToSave = pendingSaveEditor;

                // Clear the pending editor
                pendingSaveEditor = null;
            }

            try
            {
                // Make sure we're on the UI thread
                this.Invoke(() =>
                {
                    // Check if the editor is still valid
                    if (editorToSave != null && editorToSave.IsValid())
                    {
                        /* Esnure caption (and thus relative path) is accurate. */
                        var caption = WindowHelper.GetGrandparentWindowCaption(editorToSave.hWnd);
                        if (caption == "Suppress")
                        {
                            Thread.Sleep(1000);
                            caption = WindowHelper.GetGrandparentWindowCaption(editorToSave.hWnd);
                        }

                        editorToSave.Caption = caption;



                        Debug.Log($"Processing debounced SAVEPOINTREACHED for {editorToSave.RelativePath}");
                        bool selfInflictedSave = false;
                        lock (editorToSave)
                        {
                            if (editorToSave.ExpectingSavePoint)
                            {
                                // Remove the editor from the list of expecting save points
                                editorToSave.ExpectingSavePoint = false;
                                selfInflictedSave = true;
                            }
                        }

                        // App Designer saves by wholesale-replacing the editor text (its own
                        // reformat/compile output), which destroys every document-attached
                        // artifact: inlay hints, indicators, annotations. No keystroke or
                        // focus event follows, so nothing else re-runs the stylers — do it
                        // here. Clear the styler debounce first so a save right after a
                        // typing pause isn't skipped.
                        lastStylerProcessingTime.Remove(editorToSave);

                        // Code assist: the window's applied changes are in the database now. Drop
                        // their highlight (the restyle below picks that up) and read the saved
                        // programs back into each session folder of this App Designer.
                        if (AppRefiner.CodeAssist.CodeAssistSession.AnyOpen && editorToSave.AppDesignerProcess == null)
                        {
                            Debug.Log($"CodeAssist: save of '{caption}' not read back - its App Designer instance isn't known");
                        }
                        if (editorToSave.Type != EditorType.PeopleCode && editorToSave.AppDesignerProcess != null)
                        {
                            var definitionSessions = AppRefiner.CodeAssist.CodeAssistSession.ForProcess(editorToSave.AppDesignerProcess.ProcessId);
                            if (definitionSessions.Count == 0 && AppRefiner.CodeAssist.CodeAssistSession.AnyOpen)
                            {
                                Debug.Log($"CodeAssist: save in App Designer {editorToSave.AppDesignerProcess.ProcessId} not read back - " +
                                          $"no session is bound to that instance ({AppRefiner.CodeAssist.CodeAssistSession.Describe()})");
                            }
                            string savedDefinitionCaption = caption;
                            foreach (var codeAssistSession in definitionSessions)
                            {
                                Task.Run(async () =>
                                {
                                    try { await AppRefiner.CodeAssist.SaveResync.OnDefinitionSavedAsync(codeAssistSession, savedDefinitionCaption); }
                                    catch (Exception ex) { Debug.LogException(ex, "CodeAssist: reading back a save failed"); }
                                });
                            }
                        }
                        if (editorToSave.Type == EditorType.PeopleCode && editorToSave.AppDesignerProcess != null)
                        {
                            var codeAssistSessions = AppRefiner.CodeAssist.CodeAssistSession.ForProcess(editorToSave.AppDesignerProcess.ProcessId);
                            if (codeAssistSessions.Count == 0 && AppRefiner.CodeAssist.CodeAssistSession.AnyOpen)
                            {
                                Debug.Log($"CodeAssist: save in App Designer {editorToSave.AppDesignerProcess.ProcessId} not read back - " +
                                          $"no session is bound to that instance ({AppRefiner.CodeAssist.CodeAssistSession.Describe()})");
                            }
                            if (codeAssistSessions.Count > 0)
                            {
                                Debug.Log($"CodeAssist: reading back save of '{caption}' into {codeAssistSessions.Count} session(s)");
                                // The applied-change marks stay after a save (CodeAssistAppliedStyler); they go when the session closes.
                                string savedCaption = caption;
                                foreach (var codeAssistSession in codeAssistSessions)
                                {
                                    Task.Run(async () =>
                                    {
                                        try { await AppRefiner.CodeAssist.SaveResync.OnSavedAsync(codeAssistSession, savedCaption); }
                                        catch (Exception ex) { Debug.LogException(ex, "CodeAssist: reading back a save failed"); }
                                    });
                                }
                            }
                        }

                        CheckForContentChanges(editorToSave);

                        if (selfInflictedSave)
                        {
                            // AppRefiner-initiated save: restore visuals (above) but skip
                            // snapshotting/event-mapping/cache work
                            return;
                        }

                        // Save content to Snapshot database
                        if (!string.IsNullOrEmpty(editorToSave.RelativePath))
                        {
                            // Reset editor state
                            editorToSave.ContentString = ScintillaManager.GetScintillaText(editorToSave);
                            SaveSnapshot(editorToSave);
                        }

                        // Invalidate type metadata cache for this program
                        InvalidateTypeCacheForEditor(editorToSave);

                        if (editorToSave.Type == EditorType.PeopleCode && editorToSave.Caption.Contains("Application Package"))
                        {
                            /* are we in an application class */
                            var programName = TypeInferenceRunner.DetermineQualifiedName(activeEditor);
                            stylerManager?.ClearMemberCacheForClass(programName);
                        }

                        Debug.Log("Event mapping flags: " + chkEventMapping.Checked + ", " + chkEventMapXrefs.Checked);
                        if (editorToSave.Type == EditorType.PeopleCode &&
                            editorToSave.DataManager != null &&
                            (chkEventMapping.Checked || chkEventMapXrefs.Checked))
                        {
                            Debug.Log($"Processing event mapping for editor: {editorToSave.RelativePath}");
                            ProcessEventMapping();
                        }

                        // Update function cache asynchronously for PeopleCode editors
                        if (editorToSave.Type == EditorType.PeopleCode &&
                            functionCacheManager != null &&
                            editorToSave.IsParseSuccessful)
                        {
                            // Run cache update on background thread to avoid blocking save
                            Task.Run(() =>
                            {
                                try
                                {
                                    functionCacheManager.UpdateCacheForEditor(editorToSave);
                                }
                                catch (Exception ex)
                                {
                                    Debug.Log($"Error updating function cache on save: {ex.Message}");
                                }
                            });
                        }

                        if (chkBetterSQL.Checked && editorToSave.Type == EditorType.SQL)
                        {
                            ScintillaManager.ApplyBetterSQL(editorToSave);
                        }

                        /* Reapplying code folds */
                        FoldingManager.ApplyCollapsedFoldPaths(editorToSave);
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.Log($"Error processing debounced savepoint: {ex.Message}");
                Debug.Log(ex.StackTrace);
            }
        }

        /// <summary>
        /// Refreshes all editors after a database connection is established.
        /// This allows stylers and checkers that provide enhanced information when a DB connection
        /// is available to run immediately after the connection is established.
        /// </summary>
        internal void RefreshAllEditorsAfterDatabaseConnection()
        {
            if (activeAppDesigner == null)
            {
                Debug.Log("RefreshAllEditorsAfterDatabaseConnection: No active AppDesigner process");
                return;
            }

            Debug.Log("RefreshAllEditorsAfterDatabaseConnection: Refreshing all editors with new database connection");

            foreach (var editor in activeAppDesigner.Editors.Values)
            {
                try
                {
                    if (editor == null || !editor.IsValid() || editor.Type != EditorType.PeopleCode)
                    {
                        continue; // Only process valid PeopleCode editors
                    }

                    Debug.Log($"RefreshAllEditorsAfterDatabaseConnection: Processing editor {editor.RelativePath ?? "unknown"}");

                    // Clear annotations and reset styles before processing
                    ScintillaManager.ClearAnnotations(editor);
                    ScintillaManager.ResetStyles(editor);

                    // Apply dark mode if enabled
                    if (chkAutoDark.Checked)
                    {
                        ScintillaManager.SetDarkMode(editor);
                    }

                    // Process stylers with the new database connection
                    stylerManager?.ProcessStylersForEditor(editor);

                    Debug.Log($"RefreshAllEditorsAfterDatabaseConnection: Completed processing for {editor.RelativePath ?? "unknown"}");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"RefreshAllEditorsAfterDatabaseConnection: Error processing editor {editor?.RelativePath ?? "unknown"}");
                }
            }

            Debug.Log("RefreshAllEditorsAfterDatabaseConnection: Completed refresh of all editors");
        }

        /// <summary>
        /// Invalidates type metadata caches when an editor is saved.
        /// This ensures cached type information is refreshed when source code changes.
        /// </summary>
        /// <param name="editor">The editor that was saved</param>
        private void InvalidateTypeCacheForEditor(ScintillaEditor editor)
        {
            try
            {
                // Only invalidate for PeopleCode editors
                if (editor.Type != EditorType.PeopleCode)
                {
                    return;
                }

                // Get the AppDesigner process
                var appDesignerProcess = editor.AppDesignerProcess;
                if (appDesignerProcess == null)
                {
                    Debug.Log("InvalidateTypeCacheForEditor: No AppDesigner process available");
                    return;
                }

                // Saving a CI's PeopleCode can change its user-defined methods: drop the cached
                // definition and the type metadata built from it so the next lookup re-reads it.
                var openTarget = OpenTargetBuilder.CreateFromCaption(editor.Caption);
                if (openTarget?.Type == OpenTargetType.ComponentInterfacePeopleCode)
                {
                    try
                    {
                        appDesignerProcess.DataManager?.InvalidateComponentInterface(openTarget.Name);
                        appDesignerProcess.TypeResolver?.InvalidateComponentInterface(openTarget.Name);
                        Debug.Log($"InvalidateTypeCacheForEditor: Component interface '{openTarget.Name}' invalidated");
                    }
                    catch (Exception ciEx)
                    {
                        Debug.Log($"InvalidateTypeCacheForEditor: Component interface invalidate failed: {ciEx.Message}");
                    }
                }

                var qualifiedName = TypeInferenceRunner.DetermineQualifiedName(editor);

                // Evict type metadata for this program, and (inside TypeCache.Remove) the cached
                // refinements inferred from it. Don't Clear() the whole resolver: other classes
                // are still valid after one save.
                if (appDesignerProcess.TypeResolver != null)
                {
                    // A saved app class may be new: its package's class list (wildcard imports) is stale.
                    int lastColon = qualifiedName.LastIndexOf(':');
                    if (lastColon > 0 && appDesignerProcess.TypeResolver is DatabaseTypeMetadataResolver databaseResolver)
                        databaseResolver.InvalidatePackageClasses(qualifiedName[..lastColon]);

                    bool removed = appDesignerProcess.TypeResolver.Cache.Remove(qualifiedName);
                    Debug.Log(removed
                        ? $"InvalidateTypeCacheForEditor: Removed '{qualifiedName}' from TypeCache"
                        : $"InvalidateTypeCacheForEditor: '{qualifiedName}' was not in TypeCache");
                }
                else
                {
                    Debug.Log("InvalidateTypeCacheForEditor: TypeResolver is null (database not connected?)");
                }

                // Evict DB source/exists catalog cache so the next resolve re-reads SAM/DB.
                try
                {
                    appDesignerProcess.DataManager?.InvalidateAppClassCache(qualifiedName);
                    Debug.Log($"InvalidateTypeCacheForEditor: AppClass catalog cache invalidated for '{qualifiedName}'");
                }
                catch (Exception invEx)
                {
                    Debug.Log($"InvalidateTypeCacheForEditor: AppClass cache invalidate failed: {invEx.Message}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "InvalidateTypeCacheForEditor: Error invalidating type cache");
            }
        }

        // Renamed from WinEventProc and updated signature for EventHandler
        // Now debounced to prevent multiple rapid focus events
        private void HandleWindowFocusEvent(object? sender, IntPtr hwnd)
        {
            lock (focusEventLock)
            {
                // Cancel any pending focus timer
                focusDebounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);

                // Store the hwnd for later processing
                pendingFocusHwnd = hwnd;

                // Start a new timer to process this focus event after the debounce period
                focusDebounceTimer = new System.Threading.Timer(
                    ProcessFocusEvent, null, FOCUS_DEBOUNCE_MS, Timeout.Infinite);
            }
        }

        private void ProcessFocusEvent(object? _)
        {
            IntPtr hwndToProcess = IntPtr.Zero;

            lock (focusEventLock)
            {
                // If there's no pending focus hwnd, just return
                if (pendingFocusHwnd == IntPtr.Zero)
                    return;

                // Get the hwnd to process
                hwndToProcess = pendingFocusHwnd;

                // Clear the pending hwnd
                pendingFocusHwnd = IntPtr.Zero;
            }

            try
            {
                // Make sure we're on the UI thread
                this.Invoke(() =>
                {
                    ProcessWindowFocus(hwndToProcess);
                });
            }
            catch (Exception ex)
            {
                Debug.Log($"Error processing debounced focus event: {ex.Message}");
                Debug.Log(ex.StackTrace);
            }
        }

        private void ProcessWindowFocus(IntPtr hwnd)
        {
            // Check if the focused window is a Scintilla window

            WinApi.GetWindowThreadProcessId(hwnd, out var processId); // Use WinApi
            /* Handle focusing on App Designer but not an editor */
            StringBuilder windowText = new StringBuilder(256);
            WinApi.GetWindowText(hwnd, windowText, windowText.Capacity);

            if (windowText.ToString().StartsWith("Application Designer"))
            {
                if (!AppDesignerProcesses.ContainsKey(processId))
                {
                    ValidateAndCreateAppDesignerProcess(processId, hwnd);
                }
                return;
            }

            StringBuilder className = new(256);
            WinApi.GetClassName(hwnd, className, className.Capacity); // Use WinApi
            if (className.ToString().Contains("Scintilla"))
            {
                // Ensure hwnd is owned by "pside.exe"

                try
                {
                    if ("pside".Equals(Process.GetProcessById((int)processId).ProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        Debug.Log($"WinEvent detected Scintilla window focus: 0x{hwnd.ToInt64():X}");

                        // The event handler is already invoked on the correct synchronization context
                        // by WinEventService, so no need for BeginInvoke here.

                        // Handle potential focus loss on the previous editor first
                        if (activeEditor != null && hwnd != activeEditor.hWnd && !activeEditor.IsValid())
                        {
                            Debug.Log("Previous active editor lost focus or became invalid.");
                            activeEditor = null;
                        }

                        // Use SetActiveEditor to properly handle the newly focused window
                        SetActiveEditor(hwnd);


                        /* If editor doesn't have a CaptionChanged handler, set one */
                        if (activeEditor != null && !activeEditor.HasCaptionEventHander)
                        {
                            activeEditor.CaptionChanged += (s, e) =>
                            {
                                // Operate on the editor that raised the event — NOT the activeEditor
                                // field, which may point at a different editor by the time this fires
                                if (s is not ScintillaEditor changedEditor) return;

                                Debug.Log($"CaptionChanged event: Editor reused for different program. " +
                                         $"Old: '{e.OldCaption}', New: '{e.NewCaption}'");

                                var lastKnownKey = $"{changedEditor.AppDesignerProcess.ProcessId}:{changedEditor.Caption}";
                                if (lastKnownPositions.TryGetValue(lastKnownKey, out var position))
                                {
                                    ScintillaManager.SetFirstVisibleLine(changedEditor, position.FirstLine);
                                    ScintillaManager.SetCursorPosition(changedEditor, position.CursorPosition);

                                }

                                changedEditor.ContentString = ScintillaManager.GetScintillaText(changedEditor);
                                changedEditor.CollapsedFoldPaths.Clear();
                                if (chkRememberFolds.Checked)
                                {
                                    changedEditor.CollapsedFoldPaths = FoldingManager.RetrievePersistedFolds(changedEditor);
                                }

                                if (changedEditor.AppDesignerProcess.PendingSelection is SourceSpan selection)
                                {
                                    changedEditor.AppDesignerProcess.PendingSelection = null;
                                    WindowHelper.FocusWindow(changedEditor.hWnd);
                                    ScintillaManager.SetSelection(changedEditor, selection.Start.ByteIndex, selection.End.ByteIndex);

                                    // Reposition stack trace dialog if visible to avoid covering selection
                                    if (stackTraceNavigatorDialog != null && !stackTraceNavigatorDialog.IsDisposed && stackTraceNavigatorDialog.Visible)
                                    {
                                        stackTraceNavigatorDialog.AvoidSelectionOverlap(changedEditor, selection);
                                    }
                                }

                                // Clear the styler processing debounce for this editor since it's a new program
                                // This ensures stylers will run immediately even if they ran recently for the previous program
                                lastStylerProcessingTime.Remove(changedEditor);
                                Debug.Log($"CaptionChanged event: Cleared styler debounce timer for reused editor");

                                // A reused editor holds a different program now — mark dirty so
                                // CheckForContentChanges clears the previous program's annotations
                                // even if the hook's text-modified message hasn't arrived yet
                                changedEditor.MarkContentDirty();

                                Debug.Log($"CaptionChanged event: Calling CheckForContentChanges to process new program content");
                                CheckForContentChanges(changedEditor);

                            };
                        }

                        if (activeEditor != null && activeEditor.IsValid())
                        {
                            if (!activeEditor.Initialized) // Check if it's truly a *new* editor needing init
                            {
                                ProcessNewEditor(activeEditor);
                                if (activeEditor.AppDesignerProcess.PendingSelection is SourceSpan selection)
                                {
                                    activeEditor.AppDesignerProcess.PendingSelection = null;
                                    WindowHelper.FocusWindow(activeEditor.hWnd);
                                    ScintillaManager.SetSelection(activeEditor, selection.Start.ByteIndex, selection.End.ByteIndex);

                                    // Reposition stack trace dialog if visible to avoid covering selection
                                    if (stackTraceNavigatorDialog != null && !stackTraceNavigatorDialog.IsDisposed && stackTraceNavigatorDialog.Visible)
                                    {
                                        stackTraceNavigatorDialog.AvoidSelectionOverlap(activeEditor, selection);
                                    }
                                }
                            }
                            else
                            {
                                // Editor already known and initialized, check content on focus
                                CheckForContentChanges(activeEditor);
                                Debug.Log("Focus!");
                                if (activeEditor.AppDesignerProcess.PendingSelection is SourceSpan selection)
                                {
                                    activeEditor.AppDesignerProcess.PendingSelection = null;
                                    WindowHelper.FocusWindow(activeEditor.hWnd);
                                    ScintillaManager.SetSelection(activeEditor, selection.Start.ByteIndex, selection.End.ByteIndex);

                                    // Reposition stack trace dialog if visible to avoid covering selection
                                    if (stackTraceNavigatorDialog != null && !stackTraceNavigatorDialog.IsDisposed && stackTraceNavigatorDialog.Visible)
                                    {
                                        stackTraceNavigatorDialog.AvoidSelectionOverlap(activeEditor, selection);
                                    }
                                }
                            }
                        }
                        else
                        {
                            // Focused editor is null or invalid
                            if (activeEditor?.hWnd == hwnd) // If the invalid one was our active one
                            {
                                activeEditor = null; // Clear active editor
                            }
                        }
                    }
                }
                catch (ArgumentException) { /* Process might have exited */ }
            }

            // Check for any window owned by pside.exe to update activeAppDesigner
            NativeMethods.GetWindowThreadProcessId(hwnd, out var focusedProcessId);
            try
            {
                var process = Process.GetProcessById((int)processId);
                if ("pside".Equals(process.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    // Update activeAppDesigner to the process that owns this focused window
                    if (AppDesignerProcesses.TryGetValue(focusedProcessId, out var appDesignerProcess))
                    {
                        if (activeAppDesigner != appDesignerProcess)
                        {
                            activeAppDesigner = appDesignerProcess;
                            stylerManager?.ClearMemberCache(); // Clear styler member cache when switching AppDesigner processes
                            Debug.Log($"Active AppDesigner changed to process ID: {focusedProcessId}");
                            RefreshInstancesGrid(); // Active dot moved
                        }

                        // Offer the auto-connect prompt now that this App Designer is foreground.
                        // Not gated on the active App Designer changing: startup enumeration sets
                        // activeAppDesigner without real focus, and the method self-guards against
                        // re-prompting (connected / declined / not foreground).
                        OnAppDesignerForeground(appDesignerProcess);
                    }
                    else
                    {
                        // Process not yet tracked, this shouldn't happen often as creation events should handle this
                        Debug.Log($"Focus detected on untracked pside.exe process ID: {focusedProcessId}");

                        // Check if it's a pside.exe process
                        ValidateAndCreateAppDesignerProcess(focusedProcessId, process.MainWindowHandle);
                    }
                }
            }
            catch (ArgumentException) { /* Process might have exited */ }
        }

        private void HandleMainWindowShown(IntPtr hwnd)
        {
            try
            {
                // Get the process ID for the created window
                NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);

                // Check if it's a pside.exe process
                var process = Process.GetProcessById((int)processId);
                if (!"pside".Equals(process.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (process.MainWindowHandle == hwnd)
                {

                    Debug.Log($"WinEvent detected window creation in pside.exe process: PID {processId}, HWND 0x{hwnd.ToInt64():X}");

                    // Early exit if we've already tracked this process ID for AppDesigner process tracking
                    if (trackedProcessIds.Contains(processId))
                    {
                        return;
                    }

                    // Double-check if we already have this process tracked (defensive programming)
                    if (AppDesignerProcesses.ContainsKey(processId))
                    {
                        Debug.Log($"Process {processId} already tracked, adding to tracking set and skipping validation");
                        trackedProcessIds.Add(processId);
                        return;
                    }

                    // Try immediate validation for AppDesigner process tracking
                    if (ValidateAndCreateAppDesignerProcess(processId, hwnd))
                    {
                        Debug.Log($"Process {processId} immediately validated as Application Designer");
                    }
                    else
                    {
                        // Queue for retry validation
                        Debug.Log($"Process {processId} failed immediate validation!");
                    }
                }
            }
            catch (ArgumentException)
            {
                // Process might have exited or be invalid, ignore
            }
            catch (Exception ex)
            {
                Debug.Log($"Error in HandleWindowCreationEvent: {ex.Message}");
            }
        }

        /// <summary>
        /// Requests hook subclassing as soon as a Scintilla window is created in a tracked
        /// App Designer process, instead of waiting for the editor to first receive focus.
        /// The combo-box dialog may not exist yet at creation time — the subclass ACK's
        /// retry path covers that. Runs for every window creation in the system, so the
        /// tracked-process check comes first and everything else is skipped cheaply.
        /// The minimap is unaffected: it uses its own window class (AppRefinerMinimap).
        /// </summary>
        private void HandleScintillaWindowCreated(object? sender, IntPtr hwnd)
        {
            try
            {
                uint threadId = WinApi.GetWindowThreadProcessId(hwnd, out uint pid);
                if (!AppDesignerProcesses.TryGetValue(pid, out var process))
                {
                    return;
                }

                StringBuilder className = new(256);
                WinApi.GetClassName(hwnd, className, className.Capacity);
                if (!className.ToString().Contains("Scintilla"))
                {
                    return;
                }

                IntPtr parent = WindowHelper.GetParentWindow(hwnd);
                if (parent == IntPtr.Zero || !WinApi.IsWindow(parent))
                {
                    return;
                }

                Debug.Log($"Scintilla window created: 0x{hwnd.ToInt64():X} (parent 0x{parent.ToInt64():X}) — requesting subclass proactively");
                EventHookInstaller.SubclassScintillaParentWindow(threadId, parent, AppDesignerProcess.CallbackWindow, process.MainWindowHandle, process.Settings.AutoPair);
            }
            catch (Exception ex)
            {
                Debug.Log($"Error in HandleScintillaWindowCreated: {ex.Message}");
            }
        }

        /// <summary>
        /// Per-parent-HWND retry counts for incomplete editor subclass setups. Entries are
        /// removed on success or abandonment; keyed by the subclassed parent window.
        /// </summary>
        private readonly Dictionary<IntPtr, int> subclassRetryCounts = new();
        private const int MAX_SUBCLASS_RETRIES = 3;
        private const int SUBCLASS_RETRY_DELAY_MS = 500;

        /// <summary>
        /// Handles WM_AR_SUBCLASS_ACK from the hook: logs how far editor subclassing got and,
        /// when a step failed (dialog not created yet, Scintilla child not found, etc.),
        /// schedules a delayed retry. Setup can race App Designer building the editor's
        /// window hierarchy — a silent partial failure here is what kills autocomplete,
        /// the combo button, and the minimap for that editor.
        /// </summary>
        private void HandleSubclassAck(IntPtr scintillaHwnd, EventHookInstaller.SubclassAckFlags flags, IntPtr parentHwnd)
        {
            // The AppRefiner combo button lives in the ComboBox toolbar dialog, which only
            // PeopleCode editors have — HTML/SQL/StyleSheet editors have no such dialog, so
            // requiring ButtonPresent for them would retry forever until the cap. Derive the
            // expectation from the window caption rather than the tracked editor: the
            // create-time ACK can arrive before the editor is initialized on focus.
            bool expectsButton = EditorExpectsComboButton(scintillaHwnd);

            bool complete =
                flags.HasFlag(EventHookInstaller.SubclassAckFlags.ParentSubclassed) &&
                flags.HasFlag(EventHookInstaller.SubclassAckFlags.ScintillaSubclassed) &&
                (!expectsButton || flags.HasFlag(EventHookInstaller.SubclassAckFlags.ButtonPresent));

            Debug.Log($"Subclass ACK: parent=0x{parentHwnd.ToInt64():X} scintilla=0x{scintillaHwnd.ToInt64():X} flags=[{flags}] expectsButton={expectsButton} — {(complete ? "complete" : "INCOMPLETE")}");

            if (complete)
            {
                subclassRetryCounts.Remove(parentHwnd);
                return;
            }

            int attempts = subclassRetryCounts.TryGetValue(parentHwnd, out var n) ? n : 0;
            if (attempts >= MAX_SUBCLASS_RETRIES)
            {
                Debug.Log($"Subclass ACK: giving up on parent 0x{parentHwnd.ToInt64():X} after {attempts} retries");
                subclassRetryCounts.Remove(parentHwnd);
                return;
            }
            subclassRetryCounts[parentHwnd] = attempts + 1;
            Debug.Log($"Subclass ACK: scheduling retry {attempts + 1}/{MAX_SUBCLASS_RETRIES} for parent 0x{parentHwnd.ToInt64():X} in {SUBCLASS_RETRY_DELAY_MS}ms");

            Task.Delay(SUBCLASS_RETRY_DELAY_MS).ContinueWith(_ =>
            {
                try
                {
                    BeginInvoke((Action)(() => RetrySubclass(parentHwnd, scintillaHwnd)));
                }
                catch (Exception ex)
                {
                    Debug.Log($"Subclass retry: failed to marshal to UI thread: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Whether this editor should have the AppRefiner combo button — true only for
        /// PeopleCode editors, which are the only type App Designer gives the ComboBox
        /// toolbar dialog the button attaches to. Classified from the window caption so it
        /// works before the editor is tracked (the create-time ACK can precede init).
        /// Unknown/unavailable caption defaults to true so a genuinely racing PeopleCode
        /// editor still retries.
        /// </summary>
        private bool EditorExpectsComboButton(IntPtr scintillaHwnd)
        {
            if (scintillaHwnd != IntPtr.Zero)
            {
                WinApi.GetWindowThreadProcessId(scintillaHwnd, out uint pid);
                if (AppDesignerProcesses.TryGetValue(pid, out var process) &&
                    process.Editors.TryGetValue(scintillaHwnd, out var editor))
                {
                    return editor.Type == EditorType.PeopleCode;
                }
            }

            var caption = WindowHelper.GetGrandparentWindowCaption(scintillaHwnd);
            if (string.IsNullOrEmpty(caption) || caption == "Suppress")
            {
                return true; // Can't classify yet — assume it may still need the button
            }
            return caption.Contains("PeopleCode");
        }

        /// <summary>
        /// Re-posts the subclass request for an editor whose previous setup was incomplete,
        /// then re-syncs the minimap/param-names state that would have no-opped while the
        /// combo button or dialog was missing.
        /// </summary>
        private void RetrySubclass(IntPtr parentHwnd, IntPtr scintillaHwnd)
        {
            if (!WinApi.IsWindow(parentHwnd))
            {
                Debug.Log($"Subclass retry: parent 0x{parentHwnd.ToInt64():X} is gone, abandoning");
                subclassRetryCounts.Remove(parentHwnd);
                return;
            }

            uint threadId = WinApi.GetWindowThreadProcessId(parentHwnd, out uint pid);
            if (!AppDesignerProcesses.TryGetValue(pid, out var process))
            {
                Debug.Log($"Subclass retry: process {pid} no longer tracked, abandoning");
                subclassRetryCounts.Remove(parentHwnd);
                return;
            }

            Debug.Log($"Subclass retry: re-posting subclass request for parent 0x{parentHwnd.ToInt64():X}");
            EventHookInstaller.SubclassScintillaParentWindow(threadId, parentHwnd, AppDesignerProcess.CallbackWindow, process.MainWindowHandle, process.Settings.AutoPair);

            if (scintillaHwnd != IntPtr.Zero && process.Editors.TryGetValue(scintillaHwnd, out var editor))
            {
                EventHookInstaller.SetMinimap(editor, Properties.Settings.Default.miniMapOpen);
                EventHookInstaller.SetParamNames(editor, Properties.Settings.Default.showParamNames);
            }
        }

        /// <summary>
        /// Handles window shown events to detect and center modal dialogs.
        /// </summary>
        /// <summary>
        /// Evicts tracked editor state when its window is destroyed. Windows recycles HWND
        /// values, so without eviction a new editor landing on a recycled handle would
        /// resurrect a stale ScintillaEditor (old caption, type, autocomplete context,
        /// cached parse state).
        /// </summary>
        private void HandleWindowDestroyedEvent(object? sender, IntPtr hwnd)
        {
            try
            {
                foreach (var process in AppDesignerProcesses.Values)
                {
                    if (process.Editors.TryGetValue(hwnd, out var editor))
                    {
                        Debug.Log($"Editor window 0x{hwnd.ToInt64():X} destroyed — evicting tracked editor (was '{editor.Caption}')");

                        process.Editors.Remove(hwnd);
                        lastStylerProcessingTime.Remove(editor);

                        if (activeEditor == editor)
                        {
                            activeEditor = null;
                        }

                        lock (savepointLock)
                        {
                            if (pendingSaveEditor == editor)
                            {
                                pendingSaveEditor = null;
                            }
                        }

                        editor.Cleanup();

                        // The enhanced Scintilla swap fails (AR_SCINTILLA_IN_USE) while any
                        // editor window exists — e.g. when AppRefiner attached to an App
                        // Designer that already had editors open. Now that the last tracked
                        // editor is gone, retry the swap: closing all editors upgrades the
                        // process instead of requiring a pside restart. The request is
                        // posted, so pside processes it after the destroy cascade finishes;
                        // if untracked Scintilla windows still exist it fails IN_USE again
                        // and is retried on the next editor close.
                        if (process.Editors.Count == 0 &&
                            Settings.Default.useEnhancedEditor &&
                            !process.IsEnhancedEditorLoaded())
                        {
                            Debug.Log($"Last editor closed in process {process.ProcessId} — retrying enhanced Scintilla DLL swap");
                            process.LoadScintillaDll(AppDesignerProcess.ScintillaModsDirectory);
                        }

                        RefreshInstancesGrid();
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Error in HandleWindowDestroyedEvent: {ex.Message}");
            }
        }

        /// <summary>
        /// Watches an App Designer process so its tracking state is torn down when it exits.
        /// Windows recycles PIDs; without eviction, a new pside.exe landing on a recycled
        /// PID would be treated as already-tracked and get a dead AppDesignerProcess with a
        /// closed process handle — hooks never installed, memory operations silently failing.
        /// </summary>
        private void WatchAppDesignerProcessExit(uint processId)
        {
            try
            {
                var process = Process.GetProcessById((int)processId);
                // Read the start time while the process is alive (project recovery keys its
                // snapshot by id + start time); the exit code is read when it exits.
                DateTime? startUtc = null;
                try { startUtc = process.StartTime.ToUniversalTime(); } catch (Exception) { }
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) =>
                {
                    int? exitCode = null;
                    try { exitCode = process.ExitCode; } catch (Exception) { }
                    try
                    {
                        BeginInvoke(() => HandleAppDesignerProcessExit(processId, startUtc, exitCode));
                    }
                    catch (InvalidOperationException)
                    {
                        // Form handle gone (AppRefiner shutting down) — nothing to clean up for
                    }
                };

                // Guard the race where the process exited between registration and event wire-up
                if (process.HasExited)
                {
                    HandleAppDesignerProcessExit(processId);
                }
            }
            catch (ArgumentException)
            {
                // Process already gone
                HandleAppDesignerProcessExit(processId);
            }
            catch (Exception ex)
            {
                Debug.Log($"WatchAppDesignerProcessExit: failed for process {processId}: {ex.Message}");
            }
        }

        private void HandleAppDesignerProcessExit(uint processId, DateTime? startUtc = null, int? exitCode = null)
        {
            try
            {
                projectRecovery.OnExited(processId, startUtc, exitCode);
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectRecovery: exit handling failed for process {processId}: {ex.Message}");
            }

            // Code assist sessions of that App Designer have nothing to apply changes into any more.
            foreach (var codeAssistSession in AppRefiner.CodeAssist.CodeAssistSession.ForProcess(processId))
                codeAssistSession.Window?.Close();

            if (!AppDesignerProcesses.TryGetValue(processId, out var process))
            {
                trackedProcessIds.Remove(processId);
                return;
            }

            Debug.Log($"App Designer process {processId} exited — cleaning up tracking state");

            AppDesignerProcesses.Remove(processId);
            trackedProcessIds.Remove(processId);

            if (activeAppDesigner == process)
            {
                activeAppDesigner = null;
            }

            if (activeEditor?.AppDesignerProcess == process)
            {
                activeEditor = null;
            }

            foreach (var editor in process.Editors.Values)
            {
                lastStylerProcessingTime.Remove(editor);
            }

            lock (savepointLock)
            {
                if (pendingSaveEditor?.AppDesignerProcess == process)
                {
                    pendingSaveEditor = null;
                }
            }

            // Drop saved per-program positions for this process (keyed "pid:caption")
            var stalePositionKeys = lastKnownPositions.Keys
                .Where(k => k.StartsWith($"{processId}:", StringComparison.Ordinal))
                .ToList();
            foreach (var key in stalePositionKeys)
            {
                lastKnownPositions.Remove(key);
            }

            // Tear down the DB connection owned by this instance (spec §2)
            if (process.DataManager != null)
            {
                try
                {
                    process.DataManager.Disconnect();
                    process.DataManager.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.Log($"HandleAppDesignerProcessExit: error disposing DataManager for process {processId}: {ex.Message}");
                }
                process.DataManager = null;
                process.ConnectionDescription = null;
                process.ToolsVersion = null;
                process.ConnectionSettingsKey = null;
            }

            try
            {
                // Frees tracked buffers (no-ops against the dead process) and closes the handle
                process.Cleanup();
            }
            catch (Exception ex)
            {
                Debug.Log($"HandleAppDesignerProcessExit: cleanup error for process {processId}: {ex.Message}");
            }

            RefreshInstancesGrid();
        }

        private void HandleWindowShownEvent(object? sender, IntPtr hwnd)
        {
            /* Testing out "Window shown" for pside detect */

            if (settingsService == null) return;

            // Check if auto-centering is enabled
            var generalSettings = settingsService.LoadGeneralSettings();
            if (!generalSettings.AutoCenterDialogs)
            {
                return;
            }
            try
            {
                // Check if it's a standard dialog window class
                var className = new System.Text.StringBuilder(256);
                if (NativeMethods.GetClassName(hwnd, className, className.Capacity) == 0)
                {
                    return;
                }

                string windowClass = className.ToString();
                if (windowClass != "#32770")
                {
                    HandleMainWindowShown(hwnd);
                    return; // Not a standard dialog
                }

                // Get the process ID for the shown window
                NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);

                // Check if it's a pside.exe process
                var process = Process.GetProcessById((int)processId);
                if (!"pside".Equals(process.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                Debug.Log($"WinEvent detected dialog window shown in pside.exe process: PID {processId}, HWND 0x{hwnd.ToInt64():X} (class: {windowClass})");

                // Try to center the dialog
                dialogCenteringService?.TryCenterDialog(hwnd, processId);
            }
            catch (ArgumentException)
            {
                // Process might have exited or be invalid, ignore
            }
            catch (Exception ex)
            {
                Debug.Log($"Error in HandleWindowShownEvent: {ex.Message}");
            }
        }

        /// <summary>
        /// Validates if a pside.exe process is an Application Designer and creates the AppDesignerProcess if successful.
        /// This method includes retry logic for when the Results tab is not immediately available.
        /// </summary>
        /// <param name="processId">The pside.exe process ID</param>
        /// <param name="triggerWindowHandle">The window handle that triggered the validation</param>
        /// <returns>True if validation succeeded and AppDesignerProcess was created</returns>
        private bool ValidateAndCreateAppDesignerProcess(uint processId, IntPtr triggerWindowHandle)
        {
            // Clean up any existing retry for this process first
            CleanupValidationRetry(processId);

            // Try immediate validation
            bool success = ValidateAndCreateAppDesignerProcessInternal(processId, triggerWindowHandle, 0);

            if (!success)
            {
                // If immediate validation failed, it might be due to Results tab not being ready yet
                // Check if we should schedule a retry (only if the process exists and appears to be App Designer)
                try
                {
                    var process = Process.GetProcessById((int)processId);
                    if (process?.MainWindowHandle != IntPtr.Zero)
                    {
                        var caption = WindowHelper.GetWindowText(process.MainWindowHandle);
                        if (caption.StartsWith("Application Designer", StringComparison.OrdinalIgnoreCase))
                        {
                            Debug.Log($"Initial validation failed for process {processId}, scheduling retry");
                            ScheduleValidationRetry(processId, triggerWindowHandle, 1);
                            // Return true to indicate we're handling this process (even though async)
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.Log($"Exception checking process for retry eligibility {processId}: {ex.Message}");
                }
            }

            return success;
        }

        /// <summary>
        /// Internal method that performs the actual Application Designer validation without retry logic.
        /// </summary>
        /// <param name="processId">The pside.exe process ID</param>
        /// <param name="triggerWindowHandle">The window handle that triggered the validation</param>
        /// <param name="attemptNumber">The attempt number (0 for initial, 1+ for retries)</param>
        /// <returns>True if validation succeeded and AppDesignerProcess was created</returns>
        private bool ValidateAndCreateAppDesignerProcessInternal(uint processId, IntPtr triggerWindowHandle, int attemptNumber)
        {
            try
            {
                var process = Process.GetProcessById((int)processId);
                if (process?.MainWindowHandle == IntPtr.Zero)
                {
                    return false;
                }

                // Check if main window caption starts with "Application Designer"
                var caption = WindowHelper.GetWindowText(process.MainWindowHandle);
                if (!caption.StartsWith("Application Designer", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Try to find the Results ListView - this is the key validation
                var resultsListView = ResultsListHelper.FindResultsListView(processId);
                if (resultsListView == IntPtr.Zero)
                {
                    Debug.Log($"Results tab not found for process {processId} (attempt {attemptNumber})");
                    return false;
                }

                // Check if we already have this process tracked (could happen with retries)
                if (AppDesignerProcesses.ContainsKey(processId))
                {
                    Debug.Log($"Process {processId} already tracked, skipping duplicate validation");
                    return true;
                }

                // All validations passed - create and track the AppDesignerProcess
                var newProcess = new AppDesignerProcess(processId, resultsListView, GetGeneralSettingsObject(), currentShortcutFlags);
                if (Settings.Default.useEnhancedEditor)
                {
                    newProcess.LoadScintillaDll(AppDesignerProcess.ScintillaModsDirectory);
                }

                AppDesignerProcesses.Add(processId, newProcess);
                trackedProcessIds.Add(processId);
                WatchAppDesignerProcessExit(processId);
                activeAppDesigner = newProcess;

                // App Designer may have been running (with editors open) before AppRefiner
                // started — subclass and initialize any editors that already exist
                newProcess.InitExistingEditors();

                RefreshInstancesGrid();

                // Apply current theme to newly created process
                ApplyCurrentThemeToProcess(newProcess);

                // Add delayed "AppRefiner Connected!" message to Results ListView
                _ = ResultsListHelper.AddDelayedMessageToResultsList(newProcess, resultsListView, "AppRefiner Connected!", 2000);

                Debug.Log($"Successfully created AppDesignerProcess for process {processId} with Results ListView (attempt {attemptNumber})");

                /* Set the DB name */

                // Caption / signed-on state may lag process discovery. Retry DB name + SAM
                // proxy attach after a short delay (and again on activation via MaybePrompt).
                Task.Delay(1000).ContinueWith(_ =>
                {
                    this.Invoke(() =>
                    {
                        RefreshDbNameFromCaption(newProcess);

                        // Do NOT prompt unconditionally here: at startup AppRefiner enumerates every
                        // running App Designer while AppRefiner itself is foreground, and the modal
                        // dialogs (owned by background App Designer windows) would open invisibly.
                        // MaybePromptForDbConnection only prompts if this App Designer is the
                        // foreground app right now; otherwise the prompt happens on its first
                        // activation (focus) instead.
                        OnAppDesignerForeground(newProcess);
                    });
                });
                return true;
            }

            catch (Exception ex)
            {
                Debug.Log($"Exception in ValidateAndCreateAppDesignerProcessInternal for process {processId} (attempt {attemptNumber}): {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Schedules a retry attempt for Application Designer validation after a delay.
        /// </summary>
        /// <param name="processId">The process ID to retry validation for</param>
        /// <param name="hwnd">The window handle associated with the process</param>
        /// <param name="attemptNumber">Current attempt number (1-based)</param>
        private void ScheduleValidationRetry(uint processId, IntPtr hwnd, int attemptNumber)
        {
            lock (validationRetryLock)
            {
                // Clean up any existing timer for this process
                CleanupValidationRetryLocked(processId);

                // Store the attempt count and window handle
                validationRetryAttempts[processId] = attemptNumber;
                validationRetryHandles[processId] = hwnd;

                // Calculate delay with exponential backoff, capped at max delay
                int delay = Math.Min(VALIDATION_RETRY_BASE_DELAY_MS * (1 << (attemptNumber - 1)), VALIDATION_RETRY_MAX_DELAY_MS);

                Debug.Log($"Scheduling validation retry #{attemptNumber} for process {processId} in {delay}ms");

                // Create and start the retry timer
                var timer = new System.Threading.Timer(RetryValidation, processId, delay, Timeout.Infinite);
                validationRetryTimers[processId] = timer;
            }
        }

        /// <summary>
        /// Timer callback that retries Application Designer validation.
        /// </summary>
        /// <param name="state">The process ID (as uint) to retry validation for</param>
        private void RetryValidation(object? state)
        {
            if (state is not uint processId)
                return;

            IntPtr hwnd;
            int attemptNumber;

            // Get the retry context under lock
            lock (validationRetryLock)
            {
                if (!validationRetryAttempts.TryGetValue(processId, out attemptNumber) ||
                    !validationRetryHandles.TryGetValue(processId, out hwnd))
                {
                    Debug.Log($"Retry validation called for process {processId} but no retry context found");
                    return;
                }
            }

            Debug.Log($"Retrying validation attempt #{attemptNumber} for process {processId}");

            try
            {
                // Try validation again — on the UI thread, NOT this timer's thread-pool
                // thread. AppDesignerProcess creation installs SetWindowsHookEx hooks
                // (which Windows removes when the installing thread exits — a retired
                // idle pool thread would silently kill them minutes later) and mutates
                // UI-owned collections.
                bool success = false;
                Invoke((Action)(() => success = ValidateAndCreateAppDesignerProcessInternal(processId, hwnd, attemptNumber)));

                if (success)
                {
                    Debug.Log($"Validation retry #{attemptNumber} succeeded for process {processId}");
                    CleanupValidationRetry(processId);
                }
                else
                {
                    // Check if we should retry again
                    if (attemptNumber < VALIDATION_RETRY_MAX_ATTEMPTS)
                    {
                        ScheduleValidationRetry(processId, hwnd, attemptNumber + 1);
                    }
                    else
                    {
                        Debug.Log($"Validation failed after {VALIDATION_RETRY_MAX_ATTEMPTS} attempts for process {processId}");
                        CleanupValidationRetry(processId);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Log($"Exception during validation retry for process {processId}: {ex.Message}");
                CleanupValidationRetry(processId);
            }
        }

        /// <summary>
        /// Cleans up retry tracking for a specific process ID.
        /// </summary>
        /// <param name="processId">The process ID to clean up</param>
        private void CleanupValidationRetry(uint processId)
        {
            lock (validationRetryLock)
            {
                CleanupValidationRetryLocked(processId);
            }
        }

        /// <summary>
        /// Internal cleanup method that must be called under validationRetryLock.
        /// </summary>
        /// <param name="processId">The process ID to clean up</param>
        private void CleanupValidationRetryLocked(uint processId)
        {
            if (validationRetryTimers.TryGetValue(processId, out var timer))
            {
                timer.Dispose();
                validationRetryTimers.Remove(processId);
            }
            validationRetryAttempts.Remove(processId);
            validationRetryHandles.Remove(processId);
        }

        // Add this new CellPainting event handler method
        private void gridRefactors_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            // Check if it's the button column (index 3) and a valid row
            if (e.ColumnIndex == 3 && e.RowIndex >= 0)
            {
                // Check the tag of the cell
                var cell = gridRefactors.Rows[e.RowIndex].Cells[e.ColumnIndex];
                if (cell.Tag?.ToString() == "NoConfig")
                {
                    // Paint the background to match the grid's default background
                    using Brush backColorBrush = new SolidBrush(SystemColors.Control);
                    using Pen gridLinePen = new(gridRefactors.GridColor, 1); // Use the grid color for the border
                                                                             // Erase the cell background
                    e.Graphics.FillRectangle(backColorBrush, e.CellBounds);

                    // Draw the grid lines (border) - Adjust coordinates slightly for standard appearance
                    e.Graphics.DrawRectangle(gridLinePen, e.CellBounds.Left - 1, e.CellBounds.Top - 1, e.CellBounds.Width, e.CellBounds.Height);

                    // Prevent default painting (including hover effects)
                    e.Handled = true;
                }
                // Allow default painting for normal button cells or other columns
            }
        }

        // Add this new CellPainting event handler method
        private void dataGridView1_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            // Check if it's the button column (index 2) and a valid row
            if (e.ColumnIndex == 2 && e.RowIndex >= 0)
            {
                // Check the tag of the cell
                var cell = dataGridView1.Rows[e.RowIndex].Cells[e.ColumnIndex];
                if (cell.Tag?.ToString() == "NoConfig")
                {
                    // Paint the background to match the grid's default background
                    using Brush backColorBrush = new SolidBrush(SystemColors.Control);
                    using Pen gridLinePen = new(dataGridView1.GridColor, 1); // Use the grid color for the border
                                                                             // Erase the cell background
                    e.Graphics.FillRectangle(backColorBrush, e.CellBounds);

                    // Draw the grid lines (border) - Adjust coordinates slightly for standard appearance
                    e.Graphics.DrawRectangle(gridLinePen, e.CellBounds.Left - 1, e.CellBounds.Top - 1, e.CellBounds.Width, e.CellBounds.Height);

                    // Prevent default painting (including hover effects)
                    e.Handled = true;
                }
                // Allow default painting for normal button cells or other columns
            }
        }

        /// <summary>
        /// Checks if a quick fix is available for an indicator at the current cursor position.
        /// </summary>
        /// <returns>True if a quick fix is available, false otherwise.</returns>
        private bool IsQuickFixAvailableAtCursor()
        {
            if (activeEditor == null || !activeEditor.IsValid())
            {
                return false;
            }

            int currentPosition = ScintillaManager.GetCursorPosition(activeEditor);

            /* if any active indicator exists that contains a quick fix that is also in range of the current position return true */

            return activeEditor.ActiveIndicators.Where(i => i.Start <= currentPosition && i.Start + i.Length >= currentPosition)
                .Any(i => i.QuickFixes.Count > 0);
        }

        /// <summary>
        /// Applies the first available quick fix found at the current cursor position.
        /// </summary>
        internal void ApplyQuickFixCommand()
        {
            if (activeEditor == null || !activeEditor.IsValid() || refactorManager == null)
            {
                return;
            }

            int position = ScintillaManager.GetCursorPosition(activeEditor);

            autoCompleteService?.ShowQuickFixSuggestions(activeEditor, position);
        }

        private void btnReportDirectory_Click(object sender, EventArgs e)
        {
            linterManager?.SetLintReportDirectory();
            txtLintReportDir.Text = Properties.Settings.Default.LintReportPath;
        }

        private void btnTNSADMIN_Click(object sender, EventArgs e)
        {
            /* Folder selection dialog and save result to TNS_ADMIN */
            using var folderDialog = new FolderBrowserDialog();
            folderDialog.Description = "Select the TNS_ADMIN directory";
            folderDialog.ShowNewFolderButton = false;
            if (string.IsNullOrEmpty(TNS_ADMIN))
            {
                folderDialog.SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            }
            else
            {
                folderDialog.SelectedPath = TNS_ADMIN;
            }
            if (folderDialog.ShowDialog(this) == DialogResult.OK)
            {
                TNS_ADMIN = folderDialog.SelectedPath;
                txtTnsAdminDir.Text = TNS_ADMIN;
                SaveSettings(); // Save all settings
                Debug.Log($"TNS_ADMIN property set to: {folderDialog.SelectedPath}");
            }
        }

        private void linkDocs_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            /* Navigate to URL */
            var si = new ProcessStartInfo("https://github.com/Gideon-Taylor/AppRefiner/blob/main/docs/README.md")
            {
                UseShellExecute = true
            };
            Process.Start(si);
            linkDocs.LinkVisited = true;
        }

        /// <summary>
        /// Opens an arbitrary code definition in the IDE by leveraging the Results list view
        /// </summary>
        /// <param name="targetString">The target string to open (e.g., class path, method signature)</param>
        /// <returns>True if operation was successful</returns>
        public bool OpenTarget(string targetString)
        {
            if (string.IsNullOrEmpty(targetString) || targetString.Length >= 256)
            {
                Debug.Log($"OpenTarget: Invalid target string length ({targetString?.Length ?? 0} chars)");
                return false;
            }

            // Use EventHookInstaller to set the open target and trigger double-click
            if (activeAppDesigner != null)
            {
                bool success = activeAppDesigner.SetOpenTarget(targetString);

                if (success)
                {
                    Debug.Log($"OpenTarget: Successfully set target '{targetString}' for thread {activeAppDesigner.MainThreadId}");
                }
                else
                {
                    Debug.Log($"OpenTarget: Failed to set target '{targetString}' for thread {activeAppDesigner.MainThreadId}");
                }
                return success;
            }
            return false;

        }

        private void btnConfigSmartOpen_Click(object sender, EventArgs e)
        {
            try
            {
                // Load current Smart Open configuration
                var currentConfig = settingsService?.LoadSmartOpenConfig() ?? SmartOpenConfig.GetDefault();

                // Create and show the configuration dialog
                using var dialog = new SmartOpenConfigDialog(currentConfig);
                dialog.StartPosition = FormStartPosition.CenterParent;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    // Save the updated configuration
                    settingsService?.SaveSmartOpenConfig(dialog.Configuration);
                    settingsService?.SaveChanges();
                }
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, "Error showing Smart Open configuration dialog");

                // Show error message to user
                Task.Delay(100).ContinueWith(_ =>
                {
                    var mainHandle = this.Handle;
                    var handleWrapper = new WindowWrapper(mainHandle);
                    new MessageBoxDialog($"Error opening Smart Open configuration: {ex.Message}",
                        "Configuration Error", MessageBoxButtons.OK, mainHandle).ShowDialog(handleWrapper);
                });
            }
        }

        private void lnkWhatsNew_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            ShowWhatsNewDialog();
        }

        private void lnkNewVersion_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            /* Navigate to URL */
            var si = new ProcessStartInfo("https://github.com/Gideon-Taylor/AppRefiner/releases/latest")
            {
                UseShellExecute = true
            };
            Process.Start(si);
            lnkNewVersion.LinkVisited = true;
        }
    }
}


