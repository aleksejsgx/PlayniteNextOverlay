using System;
using System.Runtime.InteropServices;

namespace PlayniteGameOverlay
{
    public static class WindowHelper
    {
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("dwmapi.dll")]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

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
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS
        {
            public int Left;
            public int Right;
            public int Top;
            public int Bottom;
        }

        public const int SW_RESTORE = 9;
        public const int SW_MAXIMIZE = 3;

        public const int WM_MOUSEACTIVATE = 0x0021;
        public const int WM_DWMCOMPOSITIONCHANGED = 0x031E;
        public const int MA_NOACTIVATE = 3;

        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOOLWINDOW = 0x00000080L;
        private const long WS_EX_NOACTIVATE = 0x08000000L;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOOWNERZORDER = 0x0200;

        private const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
        {
            return IntPtr.Size == 8
                ? GetWindowLongPtr64(hWnd, nIndex)
                : new IntPtr(GetWindowLong32(hWnd, nIndex));
        }

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr64(hWnd, nIndex, value)
                : new IntPtr(SetWindowLong32(hWnd, nIndex, unchecked((int)value.ToInt64())));
        }

        /// <summary>
        /// Extends the DWM frame across the full client area so a non-layered WPF window
        /// (AllowsTransparency=False) composites alpha-transparent content directly through DWM,
        /// and disables Windows 11 rounded corners / border outline.
        /// </summary>
        public static void ApplyDwmTransparency(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;

            try
            {
                var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref margins);

                int corner = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                int border = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
            }
            catch
            {
            }
        }

        /// <summary>
        /// Applies WS_EX_TOOLWINDOW (hides from Alt+Tab) and toggles WS_EX_NOACTIVATE so the
        /// overlay can appear over fullscreen games without stealing foreground focus.
        /// </summary>
        public static void ApplyOverlayWindowStyles(IntPtr hwnd, bool noActivate)
        {
            if (hwnd == IntPtr.Zero)
                return;

            try
            {
                long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                long desired = exStyle | WS_EX_TOOLWINDOW;
                if (noActivate)
                    desired |= WS_EX_NOACTIVATE;
                else
                    desired &= ~WS_EX_NOACTIVATE;

                if (desired != exStyle)
                    SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(desired));
            }
            catch
            {
            }
        }

        /// <summary>
        /// Returns the physical pixel bounds of the monitor hosting <paramref name="targetHwnd"/>
        /// (or the primary monitor if <paramref name="targetHwnd"/> is zero or invalid).
        /// </summary>
        public static bool TryGetMonitorRect(IntPtr targetHwnd, out RECT rect)
        {
            rect = default(RECT);
            try
            {
                IntPtr monitor = targetHwnd != IntPtr.Zero
                    ? MonitorFromWindow(targetHwnd, MONITOR_DEFAULTTONEAREST)
                    : MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);

                if (monitor == IntPtr.Zero)
                    return false;

                var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfoW(monitor, ref info))
                    return false;

                rect = info.rcMonitor;
                return rect.Width > 0 && rect.Height > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Places the overlay topmost across the full physical bounds of the monitor hosting
        /// <paramref name="targetHwnd"/>, without activating it when <paramref name="noActivate"/> is true.
        /// </summary>
        public static void PositionOverlayOnMonitor(IntPtr overlayHwnd, IntPtr targetHwnd, bool noActivate)
        {
            if (overlayHwnd == IntPtr.Zero)
                return;

            if (!TryGetMonitorRect(targetHwnd, out RECT rc))
                return;

            uint flags = SWP_SHOWWINDOW | SWP_NOOWNERZORDER;
            if (noActivate)
                flags |= SWP_NOACTIVATE;

            SetWindowPos(overlayHwnd, HWND_TOPMOST, rc.Left, rc.Top, rc.Width, rc.Height, flags);
        }

        public static void ForceFocusWindow(IntPtr hwnd)
        {
            IntPtr foregroundWindow = GetForegroundWindow();
            uint foregroundThread = GetWindowThreadProcessId(foregroundWindow, out _);
            uint currentThread = GetCurrentThreadId();

            AttachThreadInput(currentThread, foregroundThread, true);
            SetForegroundWindow(hwnd);
            AttachThreadInput(currentThread, foregroundThread, false);
        }

        public static bool IsFolderOpen(string folderPath)
        {
            // Move the implementation from the existing code
            return false;
        }
    }
}