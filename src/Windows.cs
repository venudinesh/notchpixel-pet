using System;
using System.Diagnostics;

namespace NotchPixel.Pet;

/// <summary>
/// Owns the two secondary windows. They are created on first use and then kept
/// alive hidden, which is how the original behaves: the Tauri windows exist from
/// startup and <c>show_settings</c> / <c>show_album</c> only make them visible.
///
/// The island window is the anchor — it is the one that survives, so closing a
/// secondary window is a hide, never a close.
/// </summary>
internal static class Windows
{
    private static PetWindow?   _main;
    private static AuxWindow?   _settings;
    private static AuxWindow?   _album;

    public static void Attach(PetWindow main) => _main = main;

    /// <summary>show_settings({ tab }) — 459 x 606 DIP, measured from the reference.</summary>
    public static object? ShowSettings(string? tab)
    {
        if (_main is null) return null;

        try
        {
            _settings ??= new AuxWindow(_main, "settings.html", 459, 606, "NotchPixel Pet Settings");

            _settings.Reveal(tab);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[windows] settings failed: {ex.Message}");
        }

        return null;
    }

    /// <summary>show_album() — 395 x 606 DIP.</summary>
    public static object? ShowAlbum()
    {
        if (_main is null) return null;

        try
        {
            _album ??= new AuxWindow(_main, "album.html", 395, 606, "Album");

            _album.Reveal();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[windows] album failed: {ex.Message}");
        }

        return null;
    }

    public static void Shutdown()
    {
        _settings?.ForceClose();
        _album?.ForceClose();
        _settings = null;
        _album = null;
    }
}
