namespace AppRefiner.Commands
{
    /// <summary>
    /// Base class for commands that can be registered in the command palette.
    /// Commands can be built-in (in Commands/BuiltIn/) or provided by plugins.
    /// Commands can optionally register keyboard shortcuts and control their enabled state dynamically.
    /// </summary>
    public abstract class BaseCommand
    {
        /// <summary>
        /// The display name of the command as it appears in the command palette.
        /// </summary>
        public abstract string CommandName { get; }

        /// <summary>
        /// A description of what the command does, shown in the command palette.
        /// </summary>
        public abstract string CommandDescription { get; }

        /// <summary>
        /// Whether this command requires an active editor to be available.
        /// If true, the command will be disabled when no editor is active.
        /// Default is true.
        /// </summary>
        public virtual bool RequiresActiveEditor => true;

        /// <summary>
        /// Optional function to dynamically determine if the command should be enabled.
        /// This is called when the command palette is opened or when determining if a shortcut should execute.
        /// Return null to always enable, or provide a function that returns true when enabled.
        /// </summary>
        public virtual Func<bool>? DynamicEnabledCheck => null;

        /// <summary>
        /// Whether the command is enabled in the given context. Defaults to
        /// <see cref="DynamicEnabledCheck"/>; override when the decision needs the context
        /// (e.g. whether the active App Designer has a database connection).
        /// </summary>
        public virtual bool IsEnabled(CommandContext context) => DynamicEnabledCheck?.Invoke() ?? true;

        /// <summary>
        /// The shortcut text that was successfully registered, or null if no shortcut is registered.
        /// This is set during initialization by the SetRegisteredShortcut method.
        /// </summary>
        protected string? RegisteredShortcutText { get; private set; }

        /// <summary>
        /// Submenu of App Designer's AppRefiner menu that lists this command. Defaults to the
        /// "Category: " prefix of <see cref="CommandName"/>, or null without one. Not used
        /// for plugin commands, which are listed under Plugins in a submenu named after the plugin.
        /// </summary>
        public virtual string? MenuCategory
        {
            get
            {
                int colon = CommandName.IndexOf(':');
                return colon > 0 ? CommandName[..colon].Trim() : null;
            }
        }

        /// <summary>
        /// The command's text in the AppRefiner menu: its name without the category prefix.
        /// </summary>
        public string MenuText => CommandName[(CommandName.IndexOf(':') + 1)..].Trim();

        /// <summary>
        /// The registered shortcut's display text, or null if none was registered.
        /// </summary>
        public string? ShortcutText => RegisteredShortcutText;

        /// <summary>
        /// Called during initialization to allow the command to register keyboard shortcuts.
        /// Override this method to register shortcuts and query availability.
        /// Use the registrar to check if shortcuts are available and register them.
        /// </summary>
        /// <param name="registrar">The shortcut registration interface for checking availability and registering shortcuts</param>
        /// <param name="commandId">The unique identifier for this command instance</param>
        /// <example>
        /// <code>
        /// public override void InitializeShortcuts(IShortcutRegistrar registrar, string commandId)
        /// {
        ///     // Try to register Ctrl+Alt+H - pass 'this' so the keyboard service can call Execute with proper context
        ///     if (registrar.TryRegisterShortcut(commandId,
        ///         ModifierKeys.Control | ModifierKeys.Alt,
        ///         Keys.H,
        ///         this))
        ///     {
        ///         SetRegisteredShortcut(registrar.GetShortcutDisplayText(
        ///             ModifierKeys.Control | ModifierKeys.Alt, Keys.H));
        ///     }
        ///     else
        ///     {
        ///         // Try alternate shortcut
        ///         if (registrar.TryRegisterShortcut(commandId,
        ///             ModifierKeys.Control | ModifierKeys.Shift,
        ///             Keys.H,
        ///             this))
        ///         {
        ///             SetRegisteredShortcut(registrar.GetShortcutDisplayText(
        ///                 ModifierKeys.Control | ModifierKeys.Shift, Keys.H));
        ///         }
        ///     }
        /// }
        /// </code>
        /// </example>
        public virtual void InitializeShortcuts(IShortcutRegistrar registrar, string commandId)
        {
            // Base implementation does nothing - override to register shortcuts
        }

        /// <summary>
        /// Gets the display name for the command including shortcut if registered.
        /// This is used in the command palette to show both the name and keyboard shortcut.
        /// </summary>
        public string GetDisplayName()
        {
            return string.IsNullOrEmpty(RegisteredShortcutText)
                ? CommandName
                : $"{CommandName} ({RegisteredShortcutText})";
        }

        /// <summary>
        /// Execute the command with the provided context.
        /// This is the main entry point for command execution, called from both the command palette
        /// and keyboard shortcuts.
        /// </summary>
        /// <param name="context">The command context containing references to AppRefiner services and the active editor</param>
        public abstract void Execute(CommandContext context);

        /// <summary>
        /// Helper method for subclasses to store the registered shortcut text.
        /// Call this from InitializeShortcuts after successfully registering a shortcut.
        /// </summary>
        /// <param name="shortcutText">The formatted shortcut text (e.g., "Ctrl+Alt+H")</param>
        protected void SetRegisteredShortcut(string shortcutText)
        {
            RegisteredShortcutText = shortcutText;
        }
    }
}
