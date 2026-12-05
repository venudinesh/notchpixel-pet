using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace NotchPixel.Pet;

public partial class PetWindow : Window
{
    // ---------------------------------------------------------------- win32

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO li);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);

    private const int VK_LBUTTON      = 0x01;
    private const int WM_NCHITTEST    = 0x0084;
    private const int HTTRANSPARENT   = -1;

    // Extended window styles.
    //
    //   WS_EX_TRANSPARENT  the only flag that makes a topmost overlay click
    //                      through for *other processes*. Toggled per frame.
    //   WS_EX_NOACTIVATE   the overlay never becomes the foreground window, so
    //                      the cat cannot hold the keyboard.
    //   WS_EX_TOOLWINDOW   keeps the pet out of Alt+Tab.
    private const int GWL_EXSTYLE       = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW  = 0x00000080;
    private const int WS_EX_NOACTIVATE  = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS margins);

    // ---------------------------------------------------------------- state

    private readonly Bridge _bridge;
    private readonly DispatcherTimer _tick;
    private readonly string _wwwRoot;

    private IntPtr _hwnd;
    private HwndSource? _src;
    private List<Rect> _hitRects = new();             // window-space, DIPs
    private long _baseExStyle;                        // ex style without our toggle
    private bool _clickThrough = true;                // WS_EX_TRANSPARENT currently on
    private bool _leftDown;                           // left button state at last pump
    private bool _ready;

    public PetWindow()
    {
        InitializeComponent();

        _wwwRoot = App.WwwRoot;
        _bridge  = new Bridge(this);

        _tick = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _tick.Tick += (_, _) => Pump();

        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _tick.Stop();
            _src?.RemoveHook(WndProc);
            Media.Stop();
            Tray.Shutdown();
            _bridge.Detach();
            SystemParameters.StaticPropertyChanged -= OnDisplayChanged;
        };

        Windows.Attach(this);

        // The page listens for screen-changed and re-runs reposition(), which is
        // how the island follows a monitor hot-plug or a resolution change.
        SystemParameters.StaticPropertyChanged += OnDisplayChanged;

        // The page's island FSM assumes it is already in "panel" mode on boot
        // (windowMode field defaults to "panel"), so the host window has to
        // start at the panel size and centred. Shrinking to the 184x24 strip is
        // the page's call, made via set_window_mode("strip").
        ResizeCentered(720, 320);
    }

    // ---------------------------------------------------------------- boot

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;

        // Transparency without WS_EX_LAYERED.
        //
        // AllowsTransparency="True" would make WPF drive the window through
        // UpdateLayeredWindow. A layered window is composited by WPF alone, and
        // this window's only real content is a WebView2 child HWND that WPF
        // cannot blend, so the page never shows. A layered window also fails to
        // receive clicks here, because the layered surface WPF presents is
        // empty.
        //
        // Instead: extend the DWM frame over the whole client area and tell the
        // WPF render target that its backdrop is alpha 0. DWM then composites
        // the desktop through every pixel the page leaves empty, and the window
        // stays an ordinary window that hit-tests normally.
        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(_hwnd, ref margins);

        // A desktop overlay must never take focus. Without these two flags the
        // full-screen roam window becomes the foreground window when the cat is
        // let out, so the next keystrokes go into a page that has nothing to do
        // with them. TOOLWINDOW also keeps the pet out of Alt+Tab.
        _baseExStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE,
            new IntPtr(_baseExStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
        _clickThrough = false;                        // style written without it

        if (HwndSource.FromHwnd(_hwnd)?.CompositionTarget is { } ct)
            ct.BackgroundColor = System.Windows.Media.Colors.Transparent;

        _src = HwndSource.FromHwnd(_hwnd);
        _src?.AddHook(WndProc);

        // Nothing is interactive until the page publishes its first rects.
        SetClickThrough(true);

        try
        {
            var env = await WebEnv.GetAsync();
            await Web.EnsureCoreWebView2Async(env);

            var core = Web.CoreWebView2;

            core.Settings.AreDefaultContextMenusEnabled    = false;
            core.Settings.AreDevToolsEnabled               = false;
            core.Settings.IsStatusBarEnabled               = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled             = false;
            core.Settings.IsSwipeNavigationEnabled         = false;

            // The whole unlock. Runs before any page script, every navigation.
            var shim = await File.ReadAllTextAsync(Path.Combine(_wwwRoot, "bridge.js"));
            await core.AddScriptToExecuteOnDocumentCreatedAsync(shim);

            core.WebMessageReceived += (_, args) => _bridge.Receive(args.WebMessageAsJson);

            // Console capture: the frontend logs "[cutti] <cmd> failed" on any
            // rejected command. Acceptance test A8 reads this stream.
            core.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled")
                .DevToolsProtocolEventReceived += (_, args) =>
                    Trace.WriteLine("[page-console] " + args.ParameterObjectAsJson);

            await core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");

            // Serve the folder from disk at the origin the bundle expects.
            core.SetVirtualHostNameToFolderMapping(
                "pet.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);

            core.Navigate("https://pet.local/index.html");

            core.NavigationCompleted += (_, args) =>
            {
                Trace.WriteLine($"[nav] ok={args.IsSuccess} status={args.HttpStatusCode}");
            };

            _ready = true;
            _tick.Start();

            Tray.Init(this, _bridge);
            Media.Start(_bridge);

            IsVisibleChanged += (_, _) =>
            {
                if (_ready && IsVisible) _bridge.Emit("window-shown", null);
            };
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"WebView2 failed to initialise.\n\n{ex.Message}",
                "NotchPixel Pet", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    // ---------------------------------------------------------------- input

    private void OnDisplayChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_ready) return;

        // WorkArea / VirtualScreen* cover resolution, DPI and monitor changes.
        var name = e.PropertyName ?? "";

        if (name.StartsWith("WorkArea", StringComparison.Ordinal) ||
            name.StartsWith("VirtualScreen", StringComparison.Ordinal) ||
            name.StartsWith("PrimaryScreen", StringComparison.Ordinal))
        {
            _bridge.Emit("screen-changed", null);
        }
    }

    private void Pump()
    {
        if (!_ready) return;
        if (!GetCursorPos(out var p)) return;

        Point local;
        try { local = PointFromScreen(new Point(p.X, p.Y)); }
        catch (InvalidOperationException) { return; }

        // Keep the desktop usable while the cat is out.
        //
        // WM_NCHITTEST cannot do this on its own: HTTRANSPARENT only redirects a
        // hit to a window owned by the *same thread*, so a click over another
        // application still targets this window and is thrown away. A window
        // region would work but it also clips painting, which cut the cat's
        // sprite off at the region edge.
        //
        // WS_EX_TRANSPARENT is the flag that makes the window invisible to the
        // mouse in every process, and it is per-window, so it follows the
        // cursor: on over dead space, off over a published interactive rect.
        // The window therefore only ever swallows input at a point the page has
        // declared interactive — the island and the cat.
        // A drag publishes a screen-sized sentinel rect so the page keeps
        // receiving pointer moves. If the release happens outside the page
        // (alt-tab, taskbar, another app), that sentinel would otherwise stay
        // in place and swallow every click on the desktop, so it is only
        // honoured while the button is actually held.
        _leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

        SetClickThrough(!HitsAny(local));

        var drag = _leftDown;

        _bridge.Emit("cursor", new
        {
            x    = Math.Round(local.X, 2),
            y    = Math.Round(local.Y, 2),
            drag
        });
    }

    /// <summary>
    /// True when the point is inside a published interactive rect.
    ///
    /// The cat's published box is its interaction box, not its drawn bounds, so
    /// the test inflates by a few DIPs: a pointer on the ears, the tail or the
    /// shadow still belongs to the cat.
    /// </summary>
    private bool HitsAny(Point local)
    {
        const double pad = 4;

        foreach (var r in _hitRects)
        {
            // Screen-sized drag sentinel: only live while a drag is in flight.
            if (r.Width > 1000 && r.Left < 0 && !_leftDown) continue;

            if (local.X >= r.Left - pad && local.X <= r.Right + pad &&
                local.Y >= r.Top  - pad && local.Y <= r.Bottom + pad)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Turn mouse transparency on or off for the whole window. On means the
    /// window is invisible to the mouse and the desktop below receives the
    /// click; off means the page receives it.
    /// </summary>
    private void SetClickThrough(bool on)
    {
        if (_hwnd == IntPtr.Zero || on == _clickThrough) return;

        _clickThrough = on;

        long ex = _baseExStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        if (on) ex |= WS_EX_TRANSPARENT;

        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    /// <summary>
    /// Answer hit testing for the exact point of every mouse message.
    ///
    /// The style toggle in Pump is the layer that works across processes; this
    /// hook keeps the answer exact for the message in flight, so a click that
    /// lands between two pumps is still routed to the page or past it.
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_NCHITTEST) return IntPtr.Zero;

        // lParam carries the screen point as two signed 16-bit words.
        long lp = lParam.ToInt64();
        int sx = (short)(lp & 0xFFFF);
        int sy = (short)((lp >> 16) & 0xFFFF);

        if (_hitRects.Count == 0)
        {
            handled = true;
            return new IntPtr(HTTRANSPARENT);
        }

        Point local;
        try { local = PointFromScreen(new Point(sx, sy)); }
        catch (InvalidOperationException) { return IntPtr.Zero; }

        if (HitsAny(local))
        {
            handled = false;
            return IntPtr.Zero;                          // let WebView2 have it
        }

        handled = true;
        return new IntPtr(HTTRANSPARENT);
    }

    // ---------------------------------------------------------------- api

    /// <summary>Rects are x,y,w,h quads in window DIPs.</summary>
    public void ApplyHitRects(double[] flat)
    {
        var list = new List<Rect>();

        if (flat is not null)
        {
            for (int i = 0; i + 3 < flat.Length; i += 4)
            {
                var w = flat[i + 2];
                var h = flat[i + 3];
                if (w <= 0 || h <= 0) continue;
                list.Add(new Rect(flat[i], flat[i + 1], w, h));
            }
        }

        _hitRects = list;
    }

    public void PlaceAt(double x, double y, double w, double h)
    {
        if (w > 0) Width  = w;
        if (h > 0) Height = h;
        Left = x;
        Top  = y;
    }

    /// <summary>
    /// Resize and re-anchor to the top-centre of the work area the island is
    /// already on. Falls back to the primary work area before the first show.
    /// </summary>
    public void ResizeCentered(double w, double h)
    {
        Width  = w;
        Height = h;

        PlaceTopCenteredOn(Screens.CurrentWorkArea(this) ?? SystemParameters.WorkArea);
    }

    /// <summary>
    /// Anchor the current size to the top-centre of an arbitrary work area (in
    /// DIPs). Used by <c>reposition</c> and <c>set_screen</c>, which can target a
    /// monitor other than the primary.
    /// </summary>
    public void PlaceTopCenteredOn(Rect area)
    {
        // The page centres the island inside the window itself, so the window
        // only has to be centred on the monitor's width.
        Left = Math.Round(area.Left + (area.Width - Width) / 2);
        Top  = Math.Round(area.Top);
    }

    public uint IdleSeconds()
    {
        var li = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>()
        };

        if (!GetLastInputInfo(ref li)) return 0;

        var elapsed = Environment.TickCount64 - li.dwTime;
        return elapsed <= 0 ? 0u : (uint)(elapsed / 1000);
    }

    /// <summary>Push a JSON message into the page. Safe from any thread.</summary>
    public void Post(string json)
    {
        if (!_ready) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            try { Web.CoreWebView2?.PostWebMessageAsJson(json); }
            catch (Exception) { /* window tearing down */ }
        });
    }
}
