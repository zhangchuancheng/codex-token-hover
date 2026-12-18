using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexUsageOverlay
{
    internal static class CodexWindow
    {
        private const int ProcessQueryLimitedInformation = 0x1000;
        private const int InsufficientBuffer = 122;
        private const int ExtendedFrameBounds = 9;

        internal static IntPtr Foreground()
        {
            return GetForegroundWindow();
        }

        internal static uint ProcessId(IntPtr window)
        {
            uint id;
            GetWindowThreadProcessId(window, out id);
            return id;
        }

        internal static bool IsCodex(IntPtr window)
        {
            if (window == IntPtr.Zero)
                return false;
            var className = new StringBuilder(64);
            GetClassName(window, className, className.Capacity);
            if (!className.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal))
                return false;

            return IsPackage(ProcessId(window));
        }

        internal static bool IsPackage(uint pid)
        {
            IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero)
                return false;
            try
            {
                int length = 0;
                if (GetPackageFamilyName(process, ref length, null) == InsufficientBuffer)
                {
                    var family = new StringBuilder(length);
                    return GetPackageFamilyName(process, ref length, family) == 0 &&
                        (family.ToString() == "OpenAI.Codex_2p2nqsd0c76g0" ||
                         family.ToString() == "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0");
                }
                return false;
            }
            finally { CloseHandle(process); }
        }

        internal static bool TryBounds(IntPtr hwnd, out Rectangle bounds, out int dpi)
        {
            bounds = Rectangle.Empty;
            dpi = 96;
            if (IsIconic(hwnd) || !IsWindowVisible(hwnd))
                return false;

            NativeRect rect;
            if (DwmGetWindowAttribute(hwnd, ExtendedFrameBounds, out rect, Marshal.SizeOf(typeof(NativeRect))) != 0 &&
                !GetWindowRect(hwnd, out rect))
                return false;

            bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            int windowDpi = GetDpiForWindow(hwnd);
            if (windowDpi > 0)
                dpi = windowDpi;
            return bounds.Width > 0 && bounds.Height > 0;
        }

        internal static Rectangle KeepOnScreen(Rectangle window, Rectangle workArea)
        {
            int x = Math.Max(workArea.Left, Math.Min(window.Left, workArea.Right - window.Width));
            int y = Math.Max(workArea.Top, Math.Min(window.Top, workArea.Bottom - window.Height));
            return new Rectangle(x, y, window.Width, window.Height);
        }

        internal static int Scale(int pixels, int dpi)
        {
            return (int)Math.Round(pixels * dpi / 96d, MidpointRounding.AwayFromZero);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { internal int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maxLength);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inherit, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetPackageFamilyName(IntPtr process, ref int length, StringBuilder name);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern int GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect rect, int size);
    }
}
