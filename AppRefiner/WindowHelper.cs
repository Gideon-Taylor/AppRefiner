namespace AppRefiner
{
    using System;
    using System.Drawing;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Windows.Forms;

    public static class WindowHelper
    {
        // Delegate for EnumWindows callback function
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        // Retrieves the handle to the foreground window (i.e. the currently focused window).
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        // Retrieves a handle to the specified window's parent or owner.
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetParent(IntPtr hWnd);

        // Copies the text of the specified window's title bar (if it has one) into a buffer.
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        public delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

        // SetWindowPos constants
        public static readonly IntPtr HWND_TOPMOST = new(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new(-2);
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_SHOWWINDOW = 0x0040;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        /// <summary>
        /// Gets the handle of the currently focused window
        /// </summary>
        /// <returns>The handle of the foreground window</returns>
        public static IntPtr GetCurrentlyFocusedWindow()
        {
            return GetForegroundWindow();
        }

        public static void FocusWindow(IntPtr hWnd)
        {
            SetForegroundWindow(hWnd);
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

        /// <summary>
        /// Given a process ID, retrieves the caption of its main window.
        /// </summary>
        /// <param name="processId">The process ID to get the main window caption for.</param>
        /// <returns>The caption text of the main window, or an empty string if not found.</returns>
        public static string GetMainWindowCaption(uint processId)
        {

            IntPtr foundWindow = IntPtr.Zero;
            string windowCaption = string.Empty;
            // Enumerate all top-level windows
            EnumWindows((hWnd, lParam) =>
            {
                // Check if this window belongs to our process
                GetWindowThreadProcessId(hWnd, out uint winProcessId);
                if (winProcessId == processId)
                {
                    // Check if window is visible and has a title
                    StringBuilder caption = new(256);
                    int length = GetWindowText(hWnd, caption, caption.Capacity);
                    windowCaption = caption.ToString();
                    if (length > 0 && windowCaption.StartsWith("Application Designer"))
                    {
                        foundWindow = hWnd;
                        return false; // Stop enumeration
                    }
                }
                return true; // Continue enumeration
            }, IntPtr.Zero);

            return windowCaption;
        }

        /// <summary>
        /// Given a window handle (hWnd), retrieves the caption of its grandparent window.
        /// If the parent or grandparent does not exist, an empty string is returned.
        /// </summary>
        /// <param name="hWnd">The handle of the starting window.</param>
        /// <returns>The caption text of the grandparent window, or an empty string if not found.</returns>
        public static string GetGrandparentWindowCaption(IntPtr hWnd)
        {
            // First, get the parent window.
            IntPtr parent = GetParent(hWnd);
            if (parent == IntPtr.Zero)
            {
                return string.Empty;
            }

            // Then, get the grandparent window.
            IntPtr grandparent = GetParent(parent);
            if (grandparent == IntPtr.Zero)
            {
                return string.Empty;
            }

            // Prepare a buffer to hold the window caption.
            StringBuilder caption = new(256);
            int length = GetWindowText(grandparent, caption, caption.Capacity);
            if (length == 0)
            {
                // A window with tabs (a style sheet's) has an untitled tab window here; the title is on its parent.
                StringBuilder className = new(256);
                GetClassName(grandparent, className, className.Capacity);
                if (className.ToString().Contains(":TabWnd:", StringComparison.Ordinal))
                    length = GetWindowText(GetParent(grandparent), caption, caption.Capacity);
            }
            return length > 0 ? caption.ToString() : string.Empty;
        }

        /// <summary>
        /// Centers a form on another window
        /// </summary>
        /// <param name="form">The form to center</param>
        /// <param name="ownerHandle">The handle of the window to center on</param>
        public static void CenterFormOnWindow(Form form, IntPtr ownerHandle)
        {
            if (ownerHandle == IntPtr.Zero)
                return;

            // Get the owner window's position
            if (GetWindowRect(ownerHandle, out RECT ownerRect))
            {
                // Calculate the center point of the owner window
                int ownerWidth = ownerRect.Right - ownerRect.Left;
                int ownerHeight = ownerRect.Bottom - ownerRect.Top;
                int ownerCenterX = ownerRect.Left + (ownerWidth / 2);
                int ownerCenterY = ownerRect.Top + (ownerHeight / 2);

                // Calculate the new position for the form
                int formX = ownerCenterX - (form.Width / 2);
                int formY = ownerCenterY - (form.Height / 2);

                // Ensure the form is not positioned off-screen
                Rectangle screenBounds = Screen.FromHandle(form.Handle).WorkingArea;
                formX = Math.Max(screenBounds.Left, Math.Min(formX, screenBounds.Right - form.Width));
                formY = Math.Max(screenBounds.Top, Math.Min(formY, screenBounds.Bottom - form.Height));

                // Set the form's position
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(formX, formY);
            }
        }

        internal static nint GetParentWindow(nint hWnd)
        {
            return GetParent(hWnd);
        }

        /// <summary>
        /// Converts client coordinates to screen coordinates
        /// </summary>
        /// <param name="hWnd">Handle to the window whose client area contains the point</param>
        /// <param name="clientPoint">Point in client coordinates</param>
        /// <returns>Point in screen coordinates</returns>
        public static Point ClientToScreen(IntPtr hWnd, Point clientPoint)
        {
            POINT point = new() { X = clientPoint.X, Y = clientPoint.Y };
            if (ClientToScreen(hWnd, ref point))
            {
                return new Point(point.X, point.Y);
            }
            return Point.Empty;
        }

        /// <summary>
        /// Gets the window text (caption) for a given window handle
        /// </summary>
        /// <param name="hWnd">Window handle</param>
        /// <returns>Window text or empty string if not found</returns>
        public static string GetWindowText(IntPtr hWnd)
        {
            const int nChars = 256;
            var buff = new StringBuilder(nChars);

            if (GetWindowText(hWnd, buff, nChars) > 0)
            {
                return buff.ToString();
            }

            return string.Empty;
        }

        /// <summary>
        /// Gets the class name for a given window handle
        /// </summary>
        /// <param name="hWnd">Window handle</param>
        /// <returns>Class name or empty string if not found</returns>
        public static string GetWindowClass(IntPtr hWnd)
        {
            var className = new StringBuilder(256);
            if (GetClassName(hWnd, className, className.Capacity) > 0)
            {
                return className.ToString();
            }
            return string.Empty;
        }

        /// <summary>
        /// Enumerates all child windows of the specified parent window
        /// </summary>
        /// <param name="hWndParent">Parent window handle</param>
        /// <param name="enumFunc">Callback function for each child window</param>
        /// <param name="lParam">Application-defined parameter</param>
        /// <returns>True if all windows were enumerated, false if callback returned false</returns>
        public static bool EnumerateChildWindows(IntPtr hWndParent, EnumChildProc enumFunc, IntPtr lParam)
        {
            return EnumChildWindows(hWndParent, enumFunc, lParam);
        }



    }

    public class WindowWrapper : IWin32Window
    {
        public WindowWrapper(IntPtr handle)
        {
            Handle = handle;
        }

        public IntPtr Handle { get; }
    }
}
