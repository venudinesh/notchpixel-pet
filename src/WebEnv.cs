using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace NotchPixel.Pet;

/// <summary>
/// One WebView2 environment for the whole process. Two environments cannot own
/// the same user-data folder, so the island and the secondary windows must share
/// this one — creating a second environment on the same profile fails.
/// </summary>
internal static class WebEnv
{
    private static Task<CoreWebView2Environment>? _task;

    public static Task<CoreWebView2Environment> GetAsync()
    {
        if (_task is not null) return _task;

        var data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NotchPixel", "Pet");

        var profile = Path.Combine(data, "EBWebView");

        Directory.CreateDirectory(profile);
        DropStaleCache(data, profile);

        _task = CoreWebView2Environment.CreateAsync(null, profile);
        return _task;
    }

    /// <summary>
    /// The page is served from a virtual host that maps straight to wwwroot, so
    /// a new build changes the files but not their URLs. WebView2 keeps HTTP and
    /// code caches across runs, which means an updated frontend can silently
    /// keep running the previous copy. The build stamp below drops those caches
    /// whenever the executable changes; nothing is lost, only re-read.
    /// </summary>
    private static void DropStaleCache(string data, string profile)
    {
        try
        {
            var stampPath = Path.Combine(data, "build.stamp");

            var exe = Environment.ProcessPath;
            var stamp = exe is not null && File.Exists(exe)
                ? File.GetLastWriteTimeUtc(exe).Ticks.ToString()
                : "0";

            if (File.Exists(stampPath) && File.ReadAllText(stampPath).Trim() == stamp)
                return;

            foreach (var name in new[] { "Cache", "Code Cache", "GPUCache", "Service Worker" })
            {
                var dir = Path.Combine(profile, "Default", name);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }

            File.WriteAllText(stampPath, stamp);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[web] cache reset skipped: {ex.Message}");
        }
    }
}
