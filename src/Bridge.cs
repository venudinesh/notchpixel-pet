using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace NotchPixel.Pet;

/// <summary>
/// The native half of the Tamanotch contract: 27 commands in, 8 events out.
/// Shapes are taken from the shipped bundle, not guessed.
/// </summary>
public sealed class Bridge
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    private readonly PetWindow _win;
    private readonly Store _store;
    private readonly Window? _self;          // window that hosts this bridge's page
    private readonly Action<string>? _post;  // how replies/events reach that page

    // One store for the whole process: the island, the settings page and the
    // album all read and write the same file, and the 250 ms debounce has to
    // see every writer.
    private static Store? _shared;
    private static bool   _storeHooked;

    // The page's last publish_status payload. The album and the settings page
    // ask for it with island_call("status") and expect it back on
    // island-status — see `pi` in main-6QRCV5QV.js. That event is a stream, not
    // a one-shot: `pi.listen` subscribes once and keeps `be` current.
    private static JsonElement? _status;

    // Windows that asked for status before the island had published anything.
    // They are flushed on the next publish rather than left hanging, because
    // `await pi.listen()` gates the rest of the settings page's startup.
    private static readonly List<Bridge> _statusWaiters = new();

    public Bridge(PetWindow win)
        : this(win, null, null) { }

    public Bridge(PetWindow win, Window? self, Action<string>? post)
    {
        _win  = win;
        _self = self;
        _post = post;

        _shared ??= new Store(Path.Combine(DataDir(), "store.json"));
        _store = _shared;

        Bus.Register(this);

        if (_self is null) Bus.Island = this;

        // One subscription for the process, not one per window: the island, the
        // settings page and the album all write the same file, and every writer
        // has to reach every reader or the settings page silently does nothing.
        if (!_storeHooked)
        {
            _storeHooked = true;

            _store.Changed += (entriesJson, wiped) =>
            {
                using var doc = JsonDocument.Parse(entriesJson);

                Bus.Broadcast("store-patch", new
                {
                    entries = doc.RootElement.Clone(),
                    wiped
                });
            };
        }
    }

    private static string DataDir()    {
        var data = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NotchPixel", "Pet");

        Directory.CreateDirectory(data);
        return data;
    }

    // ------------------------------------------------------------- inbound

    public void Receive(string json)
    {
        long id = 0;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("kind", out var kindEl)) return;
            if (kindEl.GetString() != "invoke") return;   // "listen" needs no reply

            id = root.GetProperty("id").GetInt64();
            var cmd = root.GetProperty("cmd").GetString() ?? "";

            var args = root.TryGetProperty("args", out var a) ? a : default;

            var result = Dispatch(cmd, args);
            Reply(id, result, null);

            Trace.WriteLine($"[cmd] {cmd} {Truncate(json)}");
        }
        catch (Exception ex)
        {
            Reply(id, null, ex.Message);
        }
    }

    private object? Dispatch(string cmd, JsonElement a) => cmd switch
    {
        "boot"               => new { version = App.Version, cursorPoll = true, autostarted = App.Autostarted },
        "load_store"         => _store.LoadJson(),
        "store_patch"        => _store.Patch(a),
        "store_wipe"         => _store.Wipe(),

        "set_window_mode"    => SetWindowMode(Str(a, "mode")),
        "set_hit_rects"      => SetHitRects(a),
        "reposition"         => Reposition(),
        "hide_window"        => HideWindow(),
        "quit_app"           => Quit(),

        "idle_seconds"       => _win.IdleSeconds(),
        "open_url"           => OpenUrl(Str(a, "url")),
        "keyboard_note"      => KeyboardNote(Str(a, "name"), Str(a, "text")),
        "island_call"        => IslandCall(Str(a, "method"), a),
        "log_error"          => LogError(Str(a, "message")),

        "set_tray_state"     => SetTrayState(a),
        "publish_status"     => PublishStatus(a),
        "album_save_photo"   => AlbumSave(Str(a, "name"), Str(a, "data")),
        "album_photo"        => AlbumPhoto(Str(a, "name")),

        // Roam. The cat walks the tops of real windows, so these two are the
        // whole desktop-awareness surface: one static rect, one live scan.
        "desktop_info"       => Desktop.Info(_win),
        "desktop_scan"       => Desktop.Scan(),

        "logs"               => OpenLogs(),

        "set_autostart"      => SetAutostart(a),
        "autostart_enabled"  => AutostartEnabled(),

        "show_settings"      => Windows.ShowSettings(Str(a, "tab")),
        "show_album"         => Windows.ShowAlbum(),

        "list_screens"       => Screens.List(),
        "set_screen"         => Screens.Apply(_win, Str(a, "name")),

        _ => throw new InvalidOperationException($"unknown command: {cmd}")
    };

    // ------------------------------------------------------------- outbound

    /// <summary>Drop this window from the fan-out. Called when it closes.</summary>
    public void Detach() => Bus.Unregister(this);

    private void Post(string json)
    {
        if (_post is not null) _post(json);
        else _win.Post(json);
    }

    public void Emit(string ev, object? payload)
    {
        Post(JsonSerializer.Serialize(new
        {
            kind = "event",
            @event = ev,
            eventId = 0,
            payload
        }, Json));
    }

    private void Reply(long id, object? result, string? error)
    {
        Post(JsonSerializer.Serialize(new
        {
            kind = "reply",
            id,
            result,
            error
        }, Json));
    }

    // ------------------------------------------------------------ commands

    private object? SetWindowMode(string? mode)
    {
        // Window geometry, measured from the running cutti.exe via CDP.
        // The window is NOT the island: the island is drawn on the page canvas,
        // centred, and the rest of the window stays transparent.
        //   strip  184 x 24      hidden state only (fsm "hidden")
        //   panel  720 x 320     the app's default window; island lives inside it
        //                        (compact 344x32, expanded 640x160/150/180)
        //   full   whole work area, desktop roam
        //
        // "full" is the roam surface: it has to cover the monitor the cat is on
        // and start at that monitor's origin, not the primary's.
        if (mode == "full")
        {
            var area = Screens.CurrentWorkArea(_win) ?? SystemParameters.WorkArea;

            _win.PlaceAt(area.Left, area.Top, area.Width, area.Height);
            return null;
        }

        var (w, h) = mode switch
        {
            "strip" => (184d, 24d),
            "panel" => (720d, 320d),
            _       => (720d, 320d)
        };

        _win.ResizeCentered(w, h);
        return null;
    }

    private object? SetHitRects(JsonElement a)
    {
        if (a.ValueKind != JsonValueKind.Object ||
            !a.TryGetProperty("rects", out var r) ||
            r.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        // The page sends [{x,y,w,h}, ...] — verified from Bi() in main-6QRCV5QV.js,
        // which does ls.map(t => [t.x,t.y,t.w,t.h]). Flat number arrays are
        // accepted too so a caller can hand over a packed buffer.
        //
        // Each entry may also carry k — the publisher's key: "cat", "island" or
        // "pop". The host pads the three differently, so the key rides alongside
        // the quad list rather than inside it.
        var flat  = new List<double>(r.GetArrayLength() * 4);
        var kinds = new List<string>(r.GetArrayLength());

        foreach (var item in r.EnumerateArray())
        {
            int before = flat.Count;

            if (item.ValueKind == JsonValueKind.Object)
            {
                flat.Add(Num(item, "x"));
                flat.Add(Num(item, "y"));
                flat.Add(Num(item, "w"));
                flat.Add(Num(item, "h"));
            }
            else if (item.ValueKind == JsonValueKind.Array)
            {
                // The page's Bi() builds {x,y,w,h} objects, but the packed form
                // [x,y,w,h] is accepted too — same numbers, one less parse.
                foreach (var n in item.EnumerateArray())
                    if (n.ValueKind == JsonValueKind.Number)
                        flat.Add(n.GetDouble());
            }
            else if (item.ValueKind == JsonValueKind.Number)
            {
                flat.Add(item.GetDouble());
            }

            var kind = item.ValueKind == JsonValueKind.Object &&
                       item.TryGetProperty("k", out var k) &&
                       k.ValueKind == JsonValueKind.String
                           ? k.GetString() ?? ""
                           : "";

            for (int i = before / 4; i < flat.Count / 4; i++)
                kinds.Add(kind);
        }

        _win.ApplyHitRects(flat.ToArray(), kinds.ToArray());
        return null;
    }

    private static double Num(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : 0d;

    private object? Reposition()
    {
        // Re-anchor on whichever monitor the island currently sits on, so a
        // multi-monitor setup does not snap it back to the primary.
        var current = Screens.CurrentName(_win);

        if (current is not null)
            Screens.Apply(_win, current);
        else
            _win.ResizeCentered(_win.Width, _win.Height);

        return null;
    }

    private object? HideWindow()
    {
        if (_self is not null) _self.Hide();
        else _win.Hide();
        return null;
    }

    private object? Quit()
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            Windows.Shutdown();
            Application.Current.Shutdown();
        });

        return null;
    }

    private object? OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;

        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        return null;
    }

    private object? KeyboardNote(string? name, string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        // The original writes "walked on the keyboard.txt" and opens it in
        // notepad — that is the whole joke of the feature: the cat typed on your
        // keyboard and left you a note.
        try
        {
            var dir  = Path.Combine(DataDir(), "notes");
            Directory.CreateDirectory(dir);

            var file = Path.Combine(dir, "walked on the keyboard.txt");

            File.AppendAllText(file,
                $"{(string.IsNullOrWhiteSpace(name) ? "the cat" : name)}: {text}{Environment.NewLine}");

            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{file}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[note] failed: {ex.Message}");
        }

        return null;
    }

    private object? LogError(string? message)
    {
        Trace.WriteLine($"[page] {message}");
        return null;
    }

    private object? SetTrayState(JsonElement a)
    {
        // { pomodoro, phase, minutesLeft, focusMinutes, out, musicOn } — the
        // page's single source of truth for what the tray menu says.
        Tray.Update(a.GetRawText());
        return null;
    }

    private object? PublishStatus(JsonElement a)
    {
        // The island publishes its whole status object here once a second and on
        // every change. Two things follow from that:
        //   1. the latest object is cached for island_call("status"),
        //   2. the event is re-broadcast to the other windows, because `pi.listen`
        //      is a single subscription and the album/settings header would go
        //      stale without a stream.
        if (a.ValueKind != JsonValueKind.Object ||
            !a.TryGetProperty("status", out var s) ||
            s.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var status = s.Clone();
        _status = status;

        Bridge[] waiting;

        lock (_statusWaiters)
        {
            waiting = _statusWaiters.ToArray();
            _statusWaiters.Clear();
        }

        foreach (var b in waiting)
        {
            try { b.Emit("island-status", status); }
            catch (Exception ex) { Trace.WriteLine($"[status] waiter failed: {ex.Message}"); }
        }

        if (waiting.Length > 0)
            Trace.WriteLine($"[status] flushed {waiting.Length} waiter(s)");

        Bus.BroadcastExcept(this, "island-status", status);

        return null;
    }

    private object? AlbumSave(string? name, string? base64)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(base64))
            return null;

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Tamanotch");

        Directory.CreateDirectory(dir);

        // The page sends a bare base64 body (no data: prefix) plus a filename
        // that already carries its extension — see album-BWcfU6FO.js.
        var safe = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
        if (string.IsNullOrWhiteSpace(safe)) safe = "photo.jpg";

        var path = Path.Combine(dir, safe);

        File.WriteAllBytes(path, Convert.FromBase64String(base64));
        return path;
    }

    /// <summary>
    /// Reads back a saved album photo as a bare base64 JPEG body. The frontend
    /// prepends <c>data:image/jpeg;base64,</c> itself, so the prefix must not be
    /// included here — see the <c>oe()</c> helper in album-BWcfU6FO.js.
    /// </summary>
    private object? AlbumPhoto(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var safe = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
        if (string.IsNullOrWhiteSpace(safe)) return null;

        var dir  = AlbumDir();
        var path = Path.Combine(dir, safe);

        if (!File.Exists(path)) return null;

        return Convert.ToBase64String(File.ReadAllBytes(path));
    }

    private static string AlbumDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Tamanotch");

        Directory.CreateDirectory(dir);
        return dir;
    }

    private object? OpenLogs()
    {
        // logs { open } in the original opens the log file itself, so the user
        // can read the failure the fatal dialog pointed at.
        var path = TraceLogPath();

        if (File.Exists(path)) ShellOpen(path);
        else
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) ShellOpen(dir);
        }

        return null;
    }

    private static void ShellOpen(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[shell] {path}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------ autostart

    private const string RunKey  = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // .rdata holds this as UTF-16 "Cutti", next to the "Tamanotch" product name
    // and the `"<exe>" --autostart` command format.
    private const string RunName = "Cutti";

    private object? SetAutostart(JsonElement a)
    {
        // The page calls set_autostart({ on: bool }). Accept a bare bool too so
        // a tray path can pass the value directly.
        var on = a.ValueKind == JsonValueKind.True ||
                 (a.ValueKind == JsonValueKind.Object &&
                  a.TryGetProperty("on", out var v) &&
                  (v.ValueKind == JsonValueKind.True ||
                   (v.ValueKind == JsonValueKind.String &&
                    bool.TryParse(v.GetString(), out var b) && b)));

        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key is null) return null;

        if (on)
        {
            // The original registers `"<exe>" --autostart`, and the page reads
            // that flag back through boot().autostarted.
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) key.SetValue(RunName, $"\"{exe}\" --autostart");
        }
        else
        {
            key.DeleteValue(RunName, throwOnMissingValue: false);
        }

        return null;
    }

    private object? AutostartEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is string s && s.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string TraceLogPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NotchPixel", "Pet");

        return Path.Combine(dir, "pet.log");
    }

    private object? IslandCall(string? method, JsonElement a)
    {
        if (string.IsNullOrEmpty(method)) return null;

        // "status" is a read: the caller wants the island's last published
        // status object back, delivered on the island-status event. If the
        // island has not published yet, park the caller — the next publish is at
        // most a second away, and `await pi.listen()` must not hang.
        if (method == "status")
        {
            if (_status is { } cached)
            {
                Emit("island-status", cached);
            }
            else
            {
                lock (_statusWaiters)
                    if (!_statusWaiters.Contains(this))
                        _statusWaiters.Add(this);
            }

            return null;
        }

        // Everything else is a command aimed at the island — the album says
        // "albumOpened", the tray drives pomodoro and roam. Forward it as the
        // island-call event with the original args intact.
        JsonElement? args = null;

        if (a.ValueKind == JsonValueKind.Object &&
            a.TryGetProperty("args", out var ar) &&
            ar.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            args = ar.Clone();
        }

        Bus.Broadcast("island-call", new { method, args });

        return null;
    }

    // ------------------------------------------------------------- helpers

    private static string? Str(JsonElement a, string key) =>
        a.ValueKind == JsonValueKind.Object &&
        a.TryGetProperty(key, out var v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string Truncate(string s) =>
        s.Length <= 220 ? s : s[..220] + "...";
}
