using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NotchPixel.Pet;

/// <summary>
/// The tray icon. Built straight on Shell_NotifyIcon rather than WinForms so the
/// project keeps a single UI framework and the island's message pump stays the
/// only pump in the process.
///
/// Menu order follows the original's, with the product name replaced and an
/// Exit item added at the bottom:
///
///   Open NotchPixel Pet                open
///   Let him out on the desktop         roam     (or "Call him home" when out)
///   Start pomodoro (%d min)            focus    (or "Start the next round")
///   Stop pomodoro                      stop
///   Pomodoro: %d min of focus left     (disabled status line)
///   Take the break now                 break
///   Start the break                    break
///   Pomodoro: %d min of break left     (disabled status line)
///   Album                              album
///   Play music / Pause music           music
///   Settings                           settings
///   Exit NotchPixel Pet                (native shutdown, no page round trip)
/// </summary>
internal static class Tray
{
    // ------------------------------------------------------------- win32

    private const int WM_APP        = 0x8000;
    private const int WM_TRAY       = WM_APP + 1;
    private const int WM_TASKBAR    = 0x8000 + 2;   // "TaskbarCreated" broadcast
    private const int WM_LBUTTONUP  = 0x0202;
    private const int WM_RBUTTONUP  = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const int NIM_ADD    = 0;
    private const int NIM_MODIFY = 1;
    private const int NIM_DELETE = 2;

    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON    = 0x02;
    private const int NIF_TIP     = 0x04;

    private const int MF_STRING  = 0x0000;
    private const int MF_GRAYED  = 0x0001;
    private const int MF_SEPARATOR = 0x0800;

    private const int TPM_RIGHTBUTTON = 0x0002;
    private const int TPM_RETURNCMD   = 0x0100;

    private const int IDI_APPLICATION = 32512;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int    cbSize;
        public IntPtr hWnd;
        public uint   uID;
        public uint   uFlags;
        public uint   uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint   dwState;
        public uint   dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint   uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint   dwInfoFlags;
        public Guid   guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA data);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr id, string text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y,
                                             int reserved, IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index,
                                             IntPtr[] large, IntPtr[] small, uint count);

    // ------------------------------------------------------------- state

    /// <summary>The payload the page's tray handler switches on.</summary>
    private enum Action
    {
        None = 0,
        Open,
        Roam,
        Focus,
        Break,
        Stop,
        Album,
        Music,
        Settings,
        Exit
    }

    private static PetWindow? _win;
    private static Bridge?    _bridge;
    private static IntPtr     _hwnd;
    private static IntPtr     _icon;
    private static bool       _iconOwned;
    private static bool       _added;
    private static int        _taskbarCreated;

    // Published by the page every time its pomodoro / roam / music state moves.
    private static bool _pomodoro;
    private static string _phase = "idle";
    private static int _minutesLeft;
    private static int _focusMinutes = 25;
    private static bool _out;
    private static bool _musicOn;

    // Tooltip text. The original swaps it with pomodoro state, exact format
    // recovered from .rdata (U+00B7 separator):
    //   NotchPixel Pet · focus, 25 min left
    //   NotchPixel Pet · break, 5 min left
    private static string _tip = "NotchPixel Pet";

    // ------------------------------------------------------------- lifecycle

    public static void Init(PetWindow win, Bridge bridge)
    {
        _win    = win;
        _bridge = bridge;
        _hwnd   = new WindowInteropHelper(win).Handle;

        if (_hwnd == IntPtr.Zero)
        {
            Trace.WriteLine("[tray] no hwnd");
            return;
        }

        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");

        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);

        _icon      = LoadAppIcon(out _iconOwned);
        _added     = Add();

        Trace.WriteLine($"[tray] add={_added} icon={_icon}");
    }

    public static void Shutdown()
    {
        if (_added) Remove();

        if (_icon != IntPtr.Zero && _iconOwned) DestroyIcon(_icon);

        _icon  = IntPtr.Zero;
        _added = false;
    }

    private static bool Add()
    {
        var data = NewData();
        return Shell_NotifyIcon(NIM_ADD, ref data);
    }

    private static void Remove()
    {
        var data = NewData();
        Shell_NotifyIcon(NIM_DELETE, ref data);
    }

    private static NOTIFYICONDATA NewData() => new()
    {
        cbSize           = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd             = _hwnd,
        uID              = 1,
        uFlags           = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY,
        hIcon            = _icon,
        szTip            = _tip,
        szInfo           = "",
        szInfoTitle      = ""
    };

    /// <summary>Refresh the hover text without touching the icon or the menu.</summary>
    private static void UpdateTip()
    {
        if (!_added) return;

        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd   = _hwnd,
            uID    = 1,
            uFlags = NIF_TIP,
            szTip  = _tip,
            szInfo = "",
            szInfoTitle = ""
        };

        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private static IntPtr LoadAppIcon(out bool owned)
    {
        owned = false;

        try
        {
            var exe = Environment.ProcessPath;

            if (!string.IsNullOrEmpty(exe))
            {
                var small = new IntPtr[1];
                if (ExtractIconEx(exe, 0, null!, small, 1) > 0 && small[0] != IntPtr.Zero)
                    return small[0];
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[tray] icon extract failed: {ex.Message}");
        }

        return LoadIcon(IntPtr.Zero, (IntPtr)IDI_APPLICATION);
    }

    // ------------------------------------------------------------- state in

    /// <summary>
    /// set_tray_state({ pomodoro, phase, minutesLeft, focusMinutes, out, musicOn })
    /// — the page's single source of truth for what the menu should say.
    /// </summary>
    public static void Update(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Accept both the bare state object and the { state: {...} } wrapper.
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                root.TryGetProperty("state", out var wrapped) &&
                wrapped.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                root = wrapped;
            }

            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return;

            if (root.TryGetProperty("pomodoro",    out var p) && p.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                _pomodoro = p.GetBoolean();

            if (root.TryGetProperty("phase",       out var ph) && ph.ValueKind == System.Text.Json.JsonValueKind.String)
                _phase = ph.GetString() ?? "idle";

            if (root.TryGetProperty("minutesLeft", out var ml) && ml.ValueKind == System.Text.Json.JsonValueKind.Number)
                _minutesLeft = (int)Math.Round(ml.GetDouble());

            if (root.TryGetProperty("focusMinutes", out var fm) && fm.ValueKind == System.Text.Json.JsonValueKind.Number)
                _focusMinutes = (int)Math.Round(fm.GetDouble());

            if (root.TryGetProperty("out",         out var o) && o.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                _out = o.GetBoolean();

            if (root.TryGetProperty("musicOn",     out var m) && m.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                _musicOn = m.GetBoolean();

            ApplyTip();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[tray] state parse failed: {ex.Message}");
        }
    }

    private static void ApplyTip()
    {
        var tip = _pomodoro
            ? _phase switch
            {
                "focus" => $"NotchPixel Pet \u00B7 focus, {_minutesLeft} min left",
                "break" => $"NotchPixel Pet \u00B7 break, {_minutesLeft} min left",
                _       => "NotchPixel Pet"
            }
            : "NotchPixel Pet";

        if (tip == _tip) return;

        _tip = tip;
        UpdateTip();
        Trace.WriteLine($"[tray] tip: {tip}");
    }

    // ------------------------------------------------------------- window proc

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            // lParam carries the mouse message for the icon.
            var evt = (int)lParam;

            if (evt is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowMenu();
                handled = true;
            }
            else if (evt == WM_LBUTTONUP)
            {
                Fire(Action.Open);
                handled = true;
            }

            return IntPtr.Zero;
        }

        if (_taskbarCreated != 0 && msg == _taskbarCreated)
        {
            // Explorer restarted: the icon has to be re-registered.
            _added = Add();
            Trace.WriteLine($"[tray] re-add={_added}");
        }

        return IntPtr.Zero;
    }

    // ------------------------------------------------------------- menu

    private static void ShowMenu()
    {
        if (!GetCursorPos(out var pt)) return;

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        var actions = new System.Collections.Generic.List<(int id, Action action)>();

        void Item(string text, Action action, bool enabled = true)
        {
            var id = actions.Count + 1;
            actions.Add((id, action));

            var flags = (uint)(MF_STRING | (enabled ? 0 : MF_GRAYED));
            AppendMenu(menu, flags, (IntPtr)id, text);
        }

        void Status(string text) => AppendMenu(menu, MF_STRING | MF_GRAYED, IntPtr.Zero, text);

        void Separator() => AppendMenu(menu, MF_SEPARATOR, IntPtr.Zero, "");

        Item("Open NotchPixel Pet", Action.Open);

        Item(_out ? "Call him home" : "Let him out on the desktop", Action.Roam);

        Separator();

        if (!_pomodoro)
        {
            Item($"Start pomodoro ({_focusMinutes} min)", Action.Focus);
        }
        else
        {
            switch (_phase)
            {
                case "focus":
                    Status($"Pomodoro: {_minutesLeft} min of focus left");
                    Item("Take the break now", Action.Break);
                    Item("Stop pomodoro",     Action.Stop);
                    break;

                case "break":
                    Status($"Pomodoro: {_minutesLeft} min of break left");
                    Item("Start the next round", Action.Focus);
                    Item("Stop pomodoro",        Action.Stop);
                    break;

                default:
                    Item("Start the next round", Action.Focus);
                    Item("Start the break",      Action.Break);
                    break;
            }
        }

        Separator();

        Item("Album", Action.Album);

        Item(_musicOn ? "Pause music" : "Play music", Action.Music);

        Item("Settings", Action.Settings);

        Separator();

        Item("Exit NotchPixel Pet", Action.Exit);

        // Without this the menu stays open when the user clicks elsewhere.
        SetForegroundWindow(_hwnd);

        var cmd = TrackPopupMenu(
            menu,
            TPM_RIGHTBUTTON | TPM_RETURNCMD,
            pt.X, pt.Y,
            0, _hwnd, IntPtr.Zero);

        DestroyMenu(menu);

        PostMessage(_hwnd, 0x0000, IntPtr.Zero, IntPtr.Zero);   // WM_NULL

        if (cmd <= 0) return;

        foreach (var (id, action) in actions)
            if (id == cmd)
            {
                Fire(action);
                break;
            }
    }

    private static void Fire(Action action)
    {
        // Exit is native. The page has no shutdown handler for the tray, and
        // routing through it would leave the host alive if the page is wedged.
        if (action == Action.Exit)
        {
            Trace.WriteLine("[tray] exit");

            var app = Application.Current;
            if (app is null) return;

            app.Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    Shutdown();
                    Windows.Shutdown();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[tray] exit teardown: {ex.Message}");
                }

                app.Shutdown();
            });

            return;
        }

        var payload = action switch
        {
            Action.Open     => "open",
            Action.Roam     => "roam",
            Action.Focus    => "focus",
            Action.Break    => "break",
            Action.Stop     => "stop",
            Action.Album    => "album",
            Action.Music    => "music",
            Action.Settings => "settings",
            _               => null
        };

        if (payload is null) return;

        Trace.WriteLine($"[tray] {payload}");

        // Optimistic local flip so the next menu opens with the right verb even
        // before the page's set_tray_state lands.
        switch (action)
        {
            case Action.Roam:  _out     = !_out;     break;
            case Action.Music: _musicOn = !_musicOn; break;
        }

        _bridge?.Emit("tray", payload);
    }
}
