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

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const int GWL_EXSTYLE      = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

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
    /// Screen geometry in DIPs. <c>work</c> is the primary monitor's work area,
    /// which is what the roam floor is measured against.
    /// </summary>
    public static object Info()
    {
        // SystemParameters already reports DIPs, which is the space the page
        // lays the island out in. No scale division needed here.
        var width  = (int)Math.Round(System.Windows.SystemParameters.PrimaryScreenWidth);
        var height = (int)Math.Round(System.Windows.SystemParameters.PrimaryScreenHeight);
        var work   = System.Windows.SystemParameters.WorkArea;

        return new
        {
            width,
            height,
            scale = Scale(),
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
        var scale   = Scale();
        var self    = (uint)Environment.ProcessId;
        var fg      = GetForegroundWindow();
        var windows = new List<object>();
        var fgId    = 0;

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

    /// <summary>
    /// Primary monitor scale. The page runs at devicePixelRatio 1.25 on this
    /// machine and lays the island out in DIPs, so scan results are divided by
    /// the same factor before they leave this class.
    /// </summary>
    public static double Scale()
    {
        try
        {
            using var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
            var dpi = g.DpiX;
            return dpi <= 0 ? 1.0 : dpi / 96.0;
        }
        catch
        {
            return 1.0;
        }
    }
}
