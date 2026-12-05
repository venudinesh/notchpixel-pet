using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace NotchPixel.Pet;

/// <summary>
/// One process-wide fan-out. The original is a single Tauri app with one window
/// list: <c>emit</c> from Rust reaches every window that listens, regardless of
/// which window caused it. Here the island, the settings page and the album each
/// own a WebView2, so events have to be routed deliberately.
///
/// A Bridge registers itself on construction and unregisters when its window
/// closes. <see cref="Broadcast"/> delivers to every registered bridge; the
/// sender is included, which matches Tauri (an emitting window receives its own
/// event too).
/// </summary>
internal static class Bus
{
    private static readonly List<Bridge> _bridges = new();
    private static readonly object      _gate    = new();

    public static void Register(Bridge bridge)
    {
        lock (_gate)
            if (!_bridges.Contains(bridge))
                _bridges.Add(bridge);
    }

    public static void Unregister(Bridge bridge)
    {
        lock (_gate)
            _bridges.Remove(bridge);
    }

    public static void Broadcast(string ev, object? payload)
    {
        Bridge[] copy;

        lock (_gate)
            copy = _bridges.ToArray();

        if (copy.Length > 0)
            Trace.WriteLine($"[bus] {ev} -> {copy.Length} window(s)");

        foreach (var b in copy)
        {
            try
            {
                b.Emit(ev, payload);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[bus] {ev} failed: {ex.Message}");
            }
        }
    }

    /// <summary>Deliver to every window except the sender.</summary>
    public static void BroadcastExcept(Bridge sender, string ev, object? payload)
    {
        Bridge[] copy;
        var delivered = 0;

        lock (_gate)
            copy = _bridges.ToArray();

        foreach (var b in copy)
        {
            if (ReferenceEquals(b, sender)) continue;

            try
            {
                b.Emit(ev, payload);
                delivered++;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[bus] {ev} failed: {ex.Message}");
            }
        }

        if (delivered > 0)
            Trace.WriteLine($"[bus] {ev} -> {delivered} window(s)");
    }

    /// <summary>The island bridge, which owns the native window surface.</summary>
    public static Bridge? Island { get; set; }
}
