using System.Runtime.InteropServices;
using System.Text;

namespace NotchPixel.Pet;

/// <summary>
/// Windows enumeration for the roam feature. The frontend's <c>desktop_scan</c>
/// contract (recovered from the bundle) is:
///
///   { windows: [{ id, pid, x, y, w, h }], foreground: id }
///
/// and <c>desktop_info</c> is:
///
///   { width, height, scale, work: { x, y, w, h } }
///
/// Coordinates must be in the same space the page uses (CSS/DIP pixels), so
/// every rectangle is divided by the monitor scale factor before it ships.
/// </summary>
internal static class Desktop
{
    // ---------------------------------------------------------------- interop

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        IntPtr hWnd, int attr, out RECT value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, int flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int type, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const int GWL_EXSTYLE      = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int MONITOR_DEFAULTTONEAREST    = 2;
    private const int MDT_EFFECTIVE_DPI           = 0;

    /// <summary>
    /// Shell surfaces, recovered verbatim from .rdata (src\platform\windows.rs).
    /// They are visible, topmost and always present, so without this filter the
    /// cat's terrain is the taskbar and the desktop, not the windows on top.
    /// </summary>
    private static readonly string[] ShellClasses =
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    // ------------------------------------------------------------------ info

    /// <summary>
    /// Screen geometry in DIPs, for the monitor the island is on. <c>work</c> is
    /// that monitor's work area, which is what the roam floor is measured
    /// against.
    ///
    /// <c>SystemParameters</c> is deliberately not used: it describes the
    /// primary monitor only, so on a two-display machine it reports the wrong
    /// screen the moment the cat walks to the other one.
    /// </summary>
    public static object Info(PetWindow win)
    {
        var hwnd    = new System.Windows.Interop.WindowInteropHelper(win).Handle;
        var metrics = Screens.MetricsOf(hwnd);

        // Fallback is the primary monitor, which is what SystemParameters
        // reports. It only matters before the window has a handle.
        var screen = metrics?.Monitor ?? new System.Windows.Rect(
            0, 0,
            System.Windows.SystemParameters.PrimaryScreenWidth,
            System.Windows.SystemParameters.PrimaryScreenHeight);

        var work = metrics?.Work ?? System.Windows.SystemParameters.WorkArea;

        return new
        {
            width  = (int)Math.Round(screen.Width),
            height = (int)Math.Round(screen.Height),
            scale  = ScaleOf(hwnd),
            work = new
            {
                x = (int)Math.Round(work.X),
                y = (int)Math.Round(work.Y),
                w = (int)Math.Round(work.Width),
                h = (int)Math.Round(work.Height)
            }
        };
    }

    /// <summary>
    /// Top-level windows the cat can stand on. Filtered to things a user would
    /// recognise: visible, not minimised, not tool windows, with a real area.
    /// Our own process is excluded so the pet never lands on its own host.
    /// </summary>
    public static object Scan()
    {
        var self    = (uint)Environment.ProcessId;
        var fg      = GetForegroundWindow();
        var windows = new List<object>();
        var fgId    = 0;

        // A window's rectangle is physical pixels and the page works in DIPs.
        // The divisor is the DPI of the monitor that window is on, not the
        // process-wide scale: on a mixed-DPI desk those differ, and using the
        // primary's factor puts every window on the second display in the
        // wrong place with the wrong size.
        var scales = new Dictionary<IntPtr, double>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            var ex = GetWindowLong(hWnd, GWL_EXSTYLE);
            if ((ex & WS_EX_TOOLWINDOW) != 0 || (ex & WS_EX_NOACTIVATE) != 0) return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == self) return true;

            var cls = new StringBuilder(64);
            if (GetClassName(hWnd, cls, cls.Capacity) > 0)
            {
                var name = cls.ToString();
                foreach (var shell in ShellClasses)
                    if (name == shell) return true;
            }

            // Prefer the DWM frame: GetWindowRect includes the invisible resize
            // border on Windows 10/11, which puts the cat a few pixels off.
            if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                    out var r, Marshal.SizeOf<RECT>()) != 0)
            {
                if (!GetWindowRect(hWnd, out r)) return true;
            }

            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;
            if (w < 80 || h < 60) return true;

            var hMon = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            if (!scales.TryGetValue(hMon, out var scale))
            {
                scale = DpiOf(hMon) / 96.0;
                scales[hMon] = scale;
            }

            var id = (int)hWnd;
            if (hWnd == fg) fgId = id;

            windows.Add(new
            {
                id,
                pid = (int)pid,
                x = (int)Math.Round(r.Left   / scale),
                y = (int)Math.Round(r.Top    / scale),
                w = (int)Math.Round(w        / scale),
                h = (int)Math.Round(h        / scale)
            });

            return true;
        }, IntPtr.Zero);

        return new { windows, foreground = fgId };
    }

    // ----------------------------------------------------------------- scale

    /// <summary>Effective DPI of the monitor a window sits on.</summary>
    private static uint DpiOf(IntPtr hMonitor)
    {
        if (hMonitor == IntPtr.Zero) return 96;

        try
        {
            if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out var dx, out _) == 0 && dx > 0)
                return dx;
        }
        catch { /* shcore missing: 96 is the safe assumption */ }

        return 96;
    }

    /// <summary>
    /// Scale of the monitor the island is on, for <c>desktop_info.scale</c>.
    /// The page compares it against <c>devicePixelRatio</c> to sanity-check its
    /// own viewport.
    /// </summary>
    public static double ScaleOf(IntPtr hwnd) =>
        hwnd == IntPtr.Zero
            ? 1.0
            : DpiOf(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)) / 96.0;
}
