using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace NotchPixel.Pet;

/// <summary>
/// The <c>media</c> event: native tells the page what the machine is playing so
/// the cat can react — "video" makes him sit and watch the front window,
/// "music" makes him vibe for a while (see <c>cs</c> in main-6QRCV5QV.js).
///
/// The original reads Windows' own media session, not window titles. Recovered
/// from .rdata: the WinRT type name
/// <c>Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager</c>,
/// plus two process-name lists that decide the category:
///
///   browsers  chrome msedge firefox brave opera vivaldi arc
///   players   vlc mpv netflix zune videomediaplayer plex potplayer
///             mpc-hc disney primevideo
///
/// Anything else that is actually playing is treated as music, and its title is
/// forwarded as the track. Polled at 2 s: SMTC events would be tidier, but a
/// poll keeps the whole feature on one code path and the page dedupes anyway.
/// </summary>
internal static class Media
{
    private static readonly string[] Browsers =
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc"
    };

    private static readonly string[] Players =
    {
        "vlc", "mpv", "netflix", "zune", "videomediaplayer", "plex",
        "potplayer", "mpc-hc", "disney", "primevideo"
    };

    private static CancellationTokenSource? _cts;
    private static string _playing = "nothing";
    private static string? _track;
    private static int _failures;
    private static bool _reported;

    public static void Start(Bridge bridge)
    {
        if (_cts is not null) return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var (playing, track) = await ReadAsync();

                    if (!_reported)
                    {
                        _reported = true;
                        Trace.WriteLine($"[media] poll ok, playing={playing}");
                    }

                    if (playing != _playing || track != _track)
                    {
                        _playing = playing;
                        _track   = track;

                        bridge.Emit("media", new { playing, track });
                        Trace.WriteLine($"[media] {playing} {track}");
                    }
                }
                catch (Exception ex)
                {
                    // SMTC is unavailable on some SKUs and throws during session
                    // churn. Three strikes and the poll stops rather than
                    // spinning on a broken surface.
                    if (++_failures >= 3)
                    {
                        Trace.WriteLine($"[media] disabled: {ex.Message}");
                        return;
                    }
                }

                try
                {
                    await Task.Delay(2000, token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
            }
        }, token);
    }

    public static void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    // ------------------------------------------------------------------ read

    private static async Task<(string playing, string? track)> ReadAsync()
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var session = manager.GetCurrentSession();

        if (session is null) return ("nothing", null);

        var info = session.GetPlaybackInfo();
        if (info.PlaybackStatus !=
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
        {
            return ("nothing", null);
        }

        var app = (session.SourceAppUserModelId ?? "").ToLowerInvariant();

        // Both lists are video: the shipped binary keeps them separate because a
        // browser can host anything, but every name in them is a screen.
        if (Browsers.Any(b => app.Contains(b, StringComparison.Ordinal)) ||
            Players.Any(p => app.Contains(p, StringComparison.Ordinal)))
        {
            return ("video", null);
        }

        string? title = null;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            title = props?.Title;
        }
        catch
        {
            // Title is decoration; the category is the signal.
        }

        return ("music", string.IsNullOrWhiteSpace(title) ? null : title);
    }
}
