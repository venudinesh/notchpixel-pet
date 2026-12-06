using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace NotchPixel.Pet;

/// <summary>
/// A secondary page host. The original ships three Tauri windows — the island,
/// the settings page and the album — and both secondary ones are ordinary
/// opaque windows, unlike the transparent island.
///
/// Sizes come from the reference binary measured at 125 % scale:
///   settings  574 x 758 device px  ->  459 x 606 DIP
///   album     494 x 758 device px  ->  395 x 606 DIP
///
/// The page paints its own background (settings: #000, album: a paper
/// gradient), so the window itself carries no chrome.
/// </summary>
public sealed class AuxWindow : Window
{
    private readonly WebView2 _web;
    private readonly string   _page;
    private readonly Bridge   _bridge;

    private bool _ready;
    private bool _pendingReveal;
    private string? _pendingPayload;
    private bool _allowClose;

    // The island window is TOPMOST and, in roam mode, spans the whole desktop.
    // An ordinary owned window therefore renders underneath it and — worse —
    // underneath whatever else the user has in front, so a real click on the
    // settings page lands on the window covering it. The panel has to sit in
    // the topmost band while it is visible; it drops back out when hidden so a
    // dismissed panel never floats over other applications.
    private const int  HWND_TOPMOST   = -1;
    private const int  HWND_NOTOPMOST = -2;
    private const uint SWP_NOSIZE     = 0x0001;
    private const uint SWP_NOMOVE     = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private void SetTopmost(bool on)
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;

        SetWindowPos(h, (IntPtr)(on ? HWND_TOPMOST : HWND_NOTOPMOST),
                     0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
    }

    public AuxWindow(PetWindow main, string page, double width, double height, string title)
    {
        _page = page;

        Title              = title;
        Width              = width;
        Height             = height;
        WindowStyle        = WindowStyle.None;
        ResizeMode         = ResizeMode.NoResize;
        ShowInTaskbar      = false;
        Background         = System.Windows.Media.Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _web = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.Black,
            HorizontalAlignment    = HorizontalAlignment.Stretch,
            VerticalAlignment      = VerticalAlignment.Stretch
        };

        Content = _web;

        _bridge = new Bridge(main, this, json => _web.CoreWebView2?.PostWebMessageAsJson(json));

        Loaded += OnLoaded;
        Closed += (_, _) => _bridge.Detach();

        // Alt+F4 and the page's own close button both hide: the original keeps
        // its secondary windows alive and re-shows them, and re-creating a
        // WebView2 per open would lose the page's scroll position.
        Closing += (_, e) =>
        {
            if (_allowClose) return;

            e.Cancel = true;
            Hide();
        };

        // Leaving the topmost band on hide keeps the panel from floating over
        // other applications once it is dismissed.
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) SetTopmost(false);
        };

        // Centre on the work area rather than copying the reference's stored
        // offsets, which are a stale saved position rather than a rule.
        var area = SystemParameters.WorkArea;
        Left = Math.Round(area.Left + (area.Width  - width)  / 2);
        Top  = Math.Round(area.Top  + (area.Height - height) / 2);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Trace.WriteLine($"[aux:{_page}] loaded");

        try
        {
            var env  = await WebEnv.GetAsync();
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled            = false;
            core.Settings.IsStatusBarEnabled            = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;

            core.WebMessageReceived += (_, args) => _bridge.Receive(args.WebMessageAsJson);

            var root = AppContext.BaseDirectory;
            var www  = Path.Combine(root, "wwwroot");

            core.SetVirtualHostNameToFolderMapping(
                "pet.local", www, CoreWebView2HostResourceAccessKind.Allow);

            var shim = Path.Combine(www, "bridge.js");
            if (File.Exists(shim))
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    File.ReadAllText(shim));
            }

            core.Navigate($"https://pet.local/{_page}");

            core.NavigationCompleted += (_, args) =>
            {
                Trace.WriteLine($"[aux:{_page}] nav ok={args.IsSuccess} status={args.HttpStatusCode}");

                if (!args.IsSuccess) return;

                _ready = true;

                // A first reveal usually arrives before the page is up, so the
                // window-shown event is held and flushed here.
                if (_pendingReveal)
                {
                    _pendingReveal = false;
                    _bridge.Emit("window-shown", _pendingPayload);
                    _pendingPayload = null;
                }
            };

            // Surface page errors; the secondary pages fail silently otherwise.
            var console = core.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled");
            console.DevToolsProtocolEventReceived += (_, args) =>
                Trace.WriteLine($"[aux:{_page}:console] " + args.ParameterObjectAsJson);
            await core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");

            _ready = false;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[aux:{_page}] failed: {ex.Message}");
        }
    }

    /// <summary>Close for real — used only at process shutdown.</summary>
    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>
    /// Raise the window and tell the page it is visible. Both secondary pages
    /// subscribe to <c>window-shown</c>: the album acknowledges the open, the
    /// settings page uses the payload to switch tab.
    /// </summary>
    public void Reveal(string? payload = null)
    {
        if (!IsVisible) Show();

        // Show() alone leaves the panel wherever the z-order put it, which in
        // practice is under the topmost island and under the user's foreground
        // application. Entering the topmost band is the only placement that
        // survives both; it is also what the reference does in effect, since
        // its island is not topmost while a panel is open.
        SetTopmost(true);
        Activate();

        if (!_ready)
        {
            // Page still loading: remember the request and flush it on
            // NavigationCompleted.
            _pendingReveal = true;
            _pendingPayload = payload;
            return;
        }

        _bridge.Emit("window-shown", payload);
    }
}
