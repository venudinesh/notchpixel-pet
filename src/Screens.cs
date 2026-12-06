using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NotchPixel.Pet;

/// <summary>
/// Monitor enumeration and island placement. The settings page renders the list
/// as <c>name — WxH (main)</c> and stores the chosen name in the store; the
/// native side only has to list monitors and move the island onto the chosen
/// one, anchored to the top-centre of that monitor's work area.
///
/// Tauri reports monitor sizes in physical pixels, so the list matches that.
/// Placement converts to WPF DIPs using each monitor's own DPI, because a
/// second display at a different scale would otherwise land off-centre.
/// </summary>
internal static class Screens
{
    // ------------------------------------------------------------- win32

    private const int MONITOR_DEFAULTTONEAREST = 2;
    private const int MONITORINFOF_PRIMARY     = 1;
    private const int MDT_EFFECTIVE_DPI        = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int    cbSize;
        public RECT   rcMonitor;
        public RECT   rcWork;
        public int    dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, int flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int type, out uint dpiX, out uint dpiY);

    // ------------------------------------------------------------- model

    public sealed class Monitor
    {
        public string Name    { get; init; } = "";
        public int    Width   { get; init; }
        public int    Height  { get; init; }
        public bool   Primary { get; init; }

        public RECT   Work    { get; init; }
        public uint   Dpi     { get; init; } = 96;
    }

    private static List<Monitor> Enumerate()
    {
        var list = new List<Monitor>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr hdc, ref RECT r, IntPtr d) =>
        {
            var mi = new MONITORINFOEX
            {
                cbSize   = Marshal.SizeOf<MONITORINFOEX>(),
                szDevice = ""
            };

            if (!GetMonitorInfo(h, ref mi)) return true;

            list.Add(new Monitor
            {
                Name    = mi.szDevice ?? "",
                Width   = mi.rcMonitor.Right  - mi.rcMonitor.Left,
                Height  = mi.rcMonitor.Bottom - mi.rcMonitor.Top,
                Primary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                Work    = mi.rcWork,
                Dpi     = DpiOf(h)
            });

            return true;
        }, IntPtr.Zero);

        // Primary first, then left-to-right, so the settings dropdown is stable.
        list.Sort((a, b) =>
        {
            if (a.Primary != b.Primary) return a.Primary ? -1 : 1;
            if (a.Work.Left != b.Work.Left) return a.Work.Left.CompareTo(b.Work.Left);
            return string.CompareOrdinal(a.Name, b.Name);
        });

        return list;
    }

    /// <summary>list_screens — [{ name, width, height, primary }].</summary>
    public static object[] List()
    {
        var monitors = Enumerate();
        var outList  = new object[monitors.Count];

        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            outList[i] = new
            {
                name    = m.Name,
                width   = m.Width,
                height  = m.Height,
                primary = m.Primary
            };
        }

        return outList;
    }

    /// <summary>set_screen({ name }) — move the island to that monitor.</summary>
    public static object? Apply(PetWindow win, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var monitors = Enumerate();
        Monitor? target = null;

        foreach (var m in monitors)
            if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                target = m;
                break;
            }

        target ??= monitors.Find(m => m.Primary) ?? (monitors.Count > 0 ? monitors[0] : null);
        if (target is null) return null;

        win.PlaceTopCenteredOn(ToDip(target.Work, target.Dpi));
        return null;
    }

    /// <summary>
    /// The monitor the island is currently on, by cursor-independent geometry:
    /// whichever monitor holds the window.
    ///
    /// <c>MonitorFromWindow</c> rather than <c>MonitorFromPoint</c>: the window
    /// rect is in DIPs and the monitor API wants physical pixels, so converting
    /// by hand needs the scale of the monitor the point lands on — the value
    /// being solved for. The window handle already knows which monitor it is
    /// on, at any DPI, so it is handed straight to the API.
    /// </summary>
    public static string? CurrentName(PetWindow win)
    {
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return null;

            var h = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (h == IntPtr.Zero) return null;

            var mi = new MONITORINFOEX
            {
                cbSize   = Marshal.SizeOf<MONITORINFOEX>(),
                szDevice = ""
            };

            return GetMonitorInfo(h, ref mi) ? mi.szDevice : null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[screens] current failed: {ex.Message}");
            return null;
        }
    }

    // ------------------------------------------------------------- helpers

    /// <summary>
    /// Work area (DIPs) of the monitor the island currently sits on. Used by
    /// <c>set_window_mode("full")</c>, which covers the screen the cat is on,
    /// not the primary one.
    /// </summary>
    public static Rect? CurrentWorkArea(PetWindow win)
    {
        var name = CurrentName(win);
        if (name is null) return null;

        foreach (var m in Enumerate())
            if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                return ToDip(m.Work, m.Dpi);

        return null;
    }

    /// <summary>
    /// Full monitor rect and work area of the monitor a window sits on, both in
    /// DIPs, scaled by that monitor's own DPI. <c>desktop_info</c> reports the
    /// screen the cat is on; <c>SystemParameters</c> only ever describes the
    /// primary, which is wrong the moment there are two displays.
    /// </summary>
    public static (Rect Monitor, Rect Work)? MetricsOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;

        var h = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (h == IntPtr.Zero) return null;

        var mi = new MONITORINFOEX
        {
            cbSize   = Marshal.SizeOf<MONITORINFOEX>(),
            szDevice = ""
        };

        if (!GetMonitorInfo(h, ref mi)) return null;

        var dpi = DpiOf(h);
        return (ToDip(mi.rcMonitor, dpi), ToDip(mi.rcWork, dpi));
    }

    /// <summary>Effective DPI of the monitor a window sits on. 96 when unknown.</summary>
    public static uint DpiOfWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 96;

        var h = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        return h == IntPtr.Zero ? 96 : DpiOf(h);
    }

    private static uint DpiOf(IntPtr hMonitor)
    {
        try
        {
            if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out var dx, out _) == 0 && dx > 0)
                return dx;
        }
        catch { /* shcore missing: 96 is the safe assumption */ }

        return 96;
    }

    private static Rect ToDip(RECT r, uint dpi)
    {
        var s = dpi / 96.0;

        return new Rect(
            r.Left / s,
            r.Top  / s,
            (r.Right  - r.Left) / s,
            (r.Bottom - r.Top)  / s);
    }
}
