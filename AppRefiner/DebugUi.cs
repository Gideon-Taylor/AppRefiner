using AppRefiner.Dialogs;

namespace AppRefiner
{
    /// <summary>The debug console and indicator panel (the windows behind <see cref="Debug"/>'s log in AppRefiner).</summary>
    public static class DebugUi
    {
        /// <summary>Sends <see cref="Debug"/>'s messages to the debug console. Called once at startup.</summary>
        public static void Install() => Debug.Sink = (message, type) => DebugDialog.Log(message, type);

        public static DebugDialog ShowDebugDialog(IntPtr parentHandle) => DebugDialog.ShowDialog(parentHandle);

        /// <param name="mainForm">Reference to main form for accessing active editor</param>
        public static IndicatorDebugPanel ShowIndicatorPanel(IntPtr parentHandle, MainForm mainForm) =>
            DebugDialog.ShowIndicatorPanel(parentHandle, mainForm);
    }
}
