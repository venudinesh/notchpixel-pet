using System;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace NotchPixel.Pet;

public partial class App : Application
{
    /// <summary>Directory holding index.html, assets/, sounds/, sprites/.</summary>
    public static string WwwRoot { get; } =
        Path.Combine(AppContext.BaseDirectory, "wwwroot");

    /// <summary>True when launched by the Run key rather than by the user.</summary>
    public static bool Autostarted { get; private set; }

    /// <summary>The version the page sees, taken from the assembly manifest.</summary>
    public static string Version { get; } =
        typeof(App).Assembly.GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.0.0";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Autostarted = Array.Exists(e.Args, a =>
            a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        // Everything written through Debug/Trace lands in a file beside the store,
        // so a headless run still leaves evidence.
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NotchPixel", "Pet");
            Directory.CreateDirectory(logDir);

            var listener = new TextWriterTraceListener(Path.Combine(logDir, "pet.log"));
            Trace.Listeners.Add(listener);
            Trace.AutoFlush = true;
            Trace.WriteLine($"--- start {DateTime.Now:O} autostart={Autostarted} ---");
        }
        catch (Exception)
        {
            // Logging is diagnostic only; never block startup on it.
        }

        if (!Directory.Exists(WwwRoot))
        {
            MessageBox.Show(
                $"Missing wwwroot beside the executable.\n\n{WwwRoot}",
                "NotchPixel Pet", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        // Single instance, like the original. A second launch surfaces the
        // running one instead of growing a second cat on the desktop.
        if (!ClaimSingleInstance())
        {
            Shutdown(0);
            return;
        }

        var window = new PetWindow();
        MainWindow = window;
        window.Show();
    }

    // One mutex for the process; held for the lifetime of the app.
    private static System.Threading.Mutex? _instance;

    private static bool ClaimSingleInstance()
    {
        try
        {
            _instance = new System.Threading.Mutex(true, @"Local\NotchPixel.Pet", out var created);

            if (created) return true;

            // Already running: nothing to focus from here without IPC, so exit
            // quietly rather than stacking a second island.
            _instance.Dispose();
            _instance = null;
            return false;
        }
        catch (Exception)
        {
            // Mutex unavailable (unlikely): allow the launch rather than refuse.
            return true;
        }
    }
}
