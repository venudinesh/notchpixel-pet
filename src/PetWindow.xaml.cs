using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
    //   WS_EX_NOACTIVATE   the overlay never becomes the foreground window, so
    //                      the cat cannot hold the keyboard.
    //   WS_EX_TOOLWINDOW   keeps the pet out of Alt+Tab.
    //   WS_EX_TRANSPARENT  second layer only: the window region below is what
    //                      actually routes clicks, this just covers the gap
    //                      between two region updates.
    private const int GWL_EXSTYLE       = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW  = 0x00000080;
    private const int WS_EX_NOACTIVATE  = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    // Window region: the only mechanism that removes a topmost window from hit
    // testing for *other processes*. WS_EX_TRANSPARENT alone does not do it —
    // it is a paint-ordering flag — and HTTRANSPARENT from WM_NCHITTEST only
    // redirects inside the owning thread. A region is enforced by the window
    // manager before any of that, so a click outside it never reaches this
    // process at all.
    [DllImport("gdi32.dll")]  private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")]  private static extern int CombineRgn(IntPtr dst, IntPtr a, IntPtr b, int mode);
    [DllImport("gdi32.dll")]  private static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    // WebView2 hosts its input in a separate top-level window owned by the
    // msedgewebview2 process (class Chrome_WidgetWin_1, titled after ours).
    // A region on the WPF host does not clip it: WindowFromPoint still lands
    // on that child, so the region has to be mirrored onto it as well.
    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc cb, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder buf, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder buf, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private const int RGN_OR = 2;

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
    private List<string> _hitKinds = new();           // "cat" | "island" | "pop"
    private long _baseExStyle;                        // ex style without our toggle
    private bool _clickThrough = true;                // WS_EX_TRANSPARENT currently on
    private bool _leftDown;                           // left button state at last pump
    private bool _ready;

    private bool _roam;                               // window is the full-desktop roam surface
    private string _rgnKey = "";                      // last installed region, device px
    private bool _rgnInstalled;                       // a region (even empty) is installed
    private string _rgnTargetsKey = "";               // webview windows the region was mirrored to
    private readonly List<IntPtr> _rgnTargets = new();
    private int _rgnSyncTick;                         // pump counter for region re-sync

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
        // The window region (UpdateWindowRegion) is what actually does it: the
        // roam window is shaped to the island and the cat, so the window
        // manager never hit-tests this process anywhere else and the desktop
        // below owns those pixels outright. The style toggle here is a second
        // layer for the frame between two region updates, and it keeps the
        // page from taking focus while the pointer sits on an interactive
        // rect.
        //
        // A drag publishes a screen-sized sentinel rect so the page keeps
        // receiving pointer moves. If the release happens outside the page
        // (alt-tab, taskbar, another app), that sentinel would otherwise stay
        // in place and swallow every click on the desktop, so it is only
        // honoured while the button is actually held.
        _leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

        SetClickThrough(!HitsAny(local));

        // WebView2 creates and re-creates its input window asynchronously, and
        // a region installed before it exists would leave the new window
        // unclipped. Re-resolve on a slow cadence so a late window is caught.
        if (++_rgnSyncTick >= 30)
        {
            _rgnSyncTick = 0;
            UpdateWindowRegion();
        }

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

        for (int i = 0; i < _hitRects.Count; i++)
        {
            // Speech bubbles are painted, never interactive: a click on one
            // belongs to whatever is underneath, so the region includes it but
            // hit testing does not.
            if (i < _hitKinds.Count && _hitKinds[i] == "pop") continue;

            var r = _hitRects[i];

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

        if (_leftDown)
            Trace.WriteLine($"[clickthrough] toggle mid-press on={on}");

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
    public void ApplyHitRects(double[] flat, string[] kinds)
    {
        var list = new List<Rect>();
        var kindList = new List<string>();

        if (flat is not null)
        {
            for (int i = 0; i + 3 < flat.Length; i += 4)
            {
                var w = flat[i + 2];
                var h = flat[i + 3];
                if (w <= 0 || h <= 0) continue;
                list.Add(new Rect(flat[i], flat[i + 1], w, h));

                int k = i / 4;
                kindList.Add(kinds is not null && k < kinds.Length ? kinds[k] ?? "" : "");
            }
        }

        _hitRects = list;
        _hitKinds = kindList;
        UpdateWindowRegion();
    }

    /// <summary>
    /// Shape the roam window to the rects the page says are interactive.
    ///
    /// The full-desktop roam window is topmost, so anything it still covers
    /// eats the click before the desktop or another app ever sees it. Setting
    /// WS_EX_TRANSPARENT is not enough on its own: that flag only changes paint
    /// ordering, and the click still targets this window. HTTRANSPARENT from
    /// WM_NCHITTEST is only honoured inside the owning thread. A window region
    /// is enforced by the window manager before either of those, so the region
    /// is the real fix — outside it this process does not exist for the mouse.
    ///
    /// In strip and panel mode the window is exactly the island or the room,
    /// so it keeps the default region: the whole window is the page.
    /// </summary>
    private void UpdateWindowRegion()
    {
        if (_hwnd == IntPtr.Zero) return;

        if (!_roam)
        {
            if (_rgnInstalled)
            {
                SetWindowRgn(_hwnd, IntPtr.Zero, true);
                foreach (var h in _rgnTargets) SetWindowRgn(h, IntPtr.Zero, true);
                _rgnTargets.Clear();
                _rgnInstalled = false;
                _rgnKey = "";
            }
            return;
        }

        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scale <= 0) scale = 1;

        // The published boxes are the cat's interaction bounds, not its ink,
        // and a region clips painting as well as hit testing. The cat's
        // margins are asymmetric because everything it draws outside its box
        // is above it: the ears, the speech bubble and the hearts all rise
        // from the head, while the sides only need to clear the tail and the
        // shadow. Overpadding the sides would swallow desktop clicks next to
        // the cat, so they stay tight.
        //
        // The island is the other rect and needs none of that: it paints
        // inside its own rounded box, so it gets a couple of DIPs for the
        // antialiased edge and nothing more. A tall top margin there would
        // put a dead strip under the notch.
        const double padSide   = 26;
        const double padTop    = 76;
        const double padBottom = 22;

        const double islandPadSide   = 10;
        const double islandPadTop    = 6;
        const double islandPadBottom = 10;

        // A bubble box arrives already sized to its ink, so it needs only
        // enough margin to keep the antialiased edge and the drop shadow.
        const double popPad = 3;

        var boxes = new List<(int L, int T, int R, int B)>();
        var key = new System.Text.StringBuilder();

        for (int i = 0; i < _hitRects.Count; i++)
        {
            var r = _hitRects[i];
            var kind = i < _hitKinds.Count ? _hitKinds[i] : "";

            if (r.Width <= 0 || r.Height <= 0) continue;

            // Screen-sized drag sentinel. The page publishes it so pointer
            // moves keep arriving while the cat is carried; if the release
            // lands outside the page the page never clears it, and a
            // full-screen region would swallow every desktop click for good.
            // Honour it only while the button is actually held.
            if (r.Width > 1000 && r.Left < 0 && !_leftDown) continue;

            double side;
            double top;
            double bottom;

            if (kind == "pop")
            {
                side = top = bottom = popPad;
            }
            else
            {
                // The island is flush with the top of the window and the page
                // centres it, so both are exact by construction and cannot be
                // confused with the cat, which is free to stand anywhere.
                var island = r.Top <= 0.5 &&
                             Math.Abs(r.Left + r.Width / 2 - Width / 2) < 1.5;

                side   = island ? islandPadSide   : padSide;
                top    = island ? islandPadTop    : padTop;
                bottom = island ? islandPadBottom : padBottom;
            }

            int l  = (int)Math.Floor((r.Left   - side) * scale);
            int t  = (int)Math.Floor((r.Top    - top) * scale);
            int rr = (int)Math.Ceiling((r.Right  + side) * scale);
            int bb = (int)Math.Ceiling((r.Bottom + bottom) * scale);

            key.Append(l).Append(',').Append(t).Append(',')
               .Append(rr).Append(',').Append(bb).Append(';');

            boxes.Add((l, t, rr, bb));
        }

        var next = key.ToString();

        // WebView2 keeps its input surface in its own top-level window inside
        // the msedgewebview2 process, and that window — not the WPF host — is
        // what WindowFromPoint returns. It is recreated across reloads, so the
        // target set is re-resolved on every pass rather than cached once.
        var targets = FindWebViewWindows();
        var targetsKey = string.Join(",", targets.Select(h => h.ToInt64().ToString("x")));

        if (_rgnInstalled && next == _rgnKey && targetsKey == _rgnTargetsKey)
        {
            return;
        }

        ApplyRegion(_hwnd, boxes, 0, 0);

        var hostRect = new RECT();
        GetWindowRect(_hwnd, out hostRect);

        _rgnTargets.Clear();
        foreach (var h in targets)
        {
            var wr = new RECT();
            GetWindowRect(h, out wr);
            // Region coordinates are relative to each window's own origin.
            ApplyRegion(h, boxes, hostRect.Left - wr.Left, hostRect.Top - wr.Top);
            _rgnTargets.Add(h);
        }

        _rgnInstalled = true;
        _rgnKey = next;
        _rgnTargetsKey = targetsKey;
    }

    private static void ApplyRegion(IntPtr hwnd,
                                    List<(int L, int T, int R, int B)> boxes,
                                    int dx, int dy)
    {
        IntPtr union = IntPtr.Zero;

        foreach (var b in boxes)
        {
            var part = CreateRectRgn(b.L + dx, b.T + dy, b.R + dx, b.B + dy);
            if (part == IntPtr.Zero) continue;

            if (union == IntPtr.Zero)
            {
                union = part;
            }
            else
            {
                CombineRgn(union, union, part, RGN_OR);
                DeleteObject(part);
            }
        }

        if (union == IntPtr.Zero)
        {
            // Nothing published: the cat is home and the page has nothing on
            // screen. An empty region makes the window invisible to the mouse
            // and to the eye, which is the correct state.
            union = CreateRectRgn(0, 0, 0, 0);
        }

        // SetWindowRgn takes ownership of the region; do not free it here.
        SetWindowRgn(hwnd, union, true);
    }

    /// <summary>
    /// Top-level WebView2 input windows belonging to this pet window: same
    /// title, Chrome_WidgetWin class, and a different process (msedgewebview2)
    /// from ours.
    /// </summary>
    private List<IntPtr> FindWebViewWindows()
    {
        var found = new List<IntPtr>();
        var title = Title;
        uint ownPid = (uint)Environment.ProcessId;

        EnumWindows((h, _) =>
        {
            var cls = new System.Text.StringBuilder(64);
            if (GetClassNameW(h, cls, 64) <= 0) return true;
            if (!cls.ToString().StartsWith("Chrome_WidgetWin", StringComparison.Ordinal))
                return true;

            var txt = new System.Text.StringBuilder(256);
            if (GetWindowTextW(h, txt, 256) <= 0) return true;
            if (txt.ToString() != title) return true;

            GetWindowThreadProcessId(h, out uint pid);
            if (pid == ownPid) return true;

            found.Add(h);
            return true;
        }, IntPtr.Zero);

        return found;
    }

    public void PlaceAt(double x, double y, double w, double h)
    {
        if (w > 0) Width  = w;
        if (h > 0) Height = h;
        Left = x;
        Top  = y;

        _roam = true;
        UpdateWindowRegion();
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

        _roam = false;
        UpdateWindowRegion();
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
