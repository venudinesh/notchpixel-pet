// bridge.js — injected before any page script via
// CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync.
//
// Satisfies the three globals the Tamanotch frontend probes:
//   window.__TAURI_INTERNALS__                .invoke .transformCallback .unregisterCallback .convertFileSrc
//   window.__TAURI_EVENT_PLUGIN_INTERNALS__   .unregisterListener
//
// The frontend's own guard is:
//   const st = typeof window < "u" && "__TAURI_INTERNALS__" in window;
// If `st` is false every native call short-circuits to null and the app runs in
// degraded browser mode. This file makes `st` true.

(function () {
  "use strict";

  var callbacks = new Map();   // callbackId -> fn
  var listeners = new Map();   // event name -> Set<callbackId>
  var pending   = new Map();   // requestId  -> {resolve, reject}
  var nextId    = 1;

  function post(msg) {
    window.chrome.webview.postMessage(msg);
  }

  window.chrome.webview.addEventListener("message", function (e) {
    var m = e.data;
    if (!m || !m.kind) return;

    if (m.kind === "reply") {
      var p = pending.get(m.id);
      if (!p) return;
      pending.delete(m.id);
      if (m.error) p.reject(new Error(m.error));
      else         p.resolve(m.result);
      return;
    }

    if (m.kind === "event") {
      var set = listeners.get(m.event);
      if (!set) return;
      var envelope = { event: m.event, id: m.eventId || 0, payload: m.payload };
      set.forEach(function (id) {
        var fn = callbacks.get(id);
        if (!fn) return;
        try { fn(envelope); }
        catch (err) { console.error("[bridge] listener threw", m.event, err); }
      });
    }
  });

  window.__TAURI_INTERNALS__ = {
    transformCallback: function (fn) {
      var id = nextId++;
      callbacks.set(id, fn);
      return id;
    },

    unregisterCallback: function (id) {
      callbacks.delete(id);
    },

    convertFileSrc: function (path) {
      return path;
    },

    invoke: function (cmd, args) {
      args = args || {};

      // Event plugin routes never reach C#. They only manage the callback map.
      if (cmd === "plugin:event|listen") {
        var ev  = args.event;
        var hid = args.handler;
        if (!listeners.has(ev)) listeners.set(ev, new Set());
        listeners.get(ev).add(hid);
        post({ kind: "listen", event: ev });
        return Promise.resolve(hid);
      }

      if (cmd === "plugin:event|unlisten") {
        var le = args.event;
        if (listeners.has(le)) listeners.get(le).delete(args.eventId);
        return Promise.resolve();
      }

      var id = nextId++;
      return new Promise(function (resolve, reject) {
        pending.set(id, { resolve: resolve, reject: reject });
        post({ kind: "invoke", id: id, cmd: cmd, args: args });
      });
    }
  };

  window.__TAURI_EVENT_PLUGIN_INTERNALS__ = {
    unregisterListener: function (event, id) {
      if (listeners.has(event)) listeners.get(event).delete(id);
    }
  };

  // The frontend calls this during teardown to clear any dangling subscription.
  window.addEventListener("beforeunload", function () {
    listeners.clear();
    callbacks.clear();
    pending.clear();
  });
})();
