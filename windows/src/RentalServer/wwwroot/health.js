// Slotify web panel: "Health" page (broker, coin box, database, units) with
// reconnect, coin-slot LED off and diagnostics export.
(function () {
  "use strict";

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
  function hms(sec) {
    var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60), s = sec % 60;
    return h + ":" + String(m).padStart(2, "0") + ":" + String(s).padStart(2, "0");
  }
  function toast(ok, message) {
    var t = $("toast");
    t.textContent = "";
    t.className = "toast on " + (ok ? "ok" : "err");
    t.appendChild(el("span", "ic", ok ? "✓" : "!"));
    t.appendChild(el("span", null, message));
    setTimeout(function () { t.className = "toast"; }, 8000);
  }
  function post(path) {
    return fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: "{}" })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); });
  }
  function set(id, text, tone) { var e = $(id); e.textContent = text; e.className = "n hl-n " + (tone || ""); }

  function render(d) {
    set("hlBroker", d.brokerConnected ? "Connected" : "Disconnected", d.brokerConnected ? "hl-ok" : "hl-bad");
    $("hlReconnect").hidden = d.brokerConnected;
    if (!d.acceptors.length) { set("hlAcceptor", "Wala pa", "muted"); $("hlAcceptorSub").textContent = "Walang coin box na nakarehistro"; }
    else {
      var on = d.acceptors.some(function (a) { return a.isOnline; });
      set("hlAcceptor", on ? "Online" : "Offline", on ? "hl-ok" : "hl-bad");
      $("hlAcceptorSub").textContent = d.acceptors.map(function (a) {
        return a.acceptorId + " v" + (a.firmwareVersion || "?") + (a.lastRssi != null ? ", RSSI " + a.lastRssi : "");
      }).join("; ");
    }
    $("hlLedOff").disabled = !d.acceptors.some(function (a) { return a.isOnline; });
    if (d.database) { set("hlDb", d.database.sizeMb + " MB", "hl-ok"); $("hlDbSub").textContent = "SQLite, WAL " + (d.database.wal ? "oo" : "wala"); }
    else { set("hlDb", "Wala", "hl-bad"); $("hlDbSub").textContent = "Hindi makita ang database"; }
    set("hlPending", String(d.pendingCredits), d.pendingCredits ? "hl-warn" : "hl-ok");

    var body = $("hlRows");
    body.textContent = "";
    d.stations.forEach(function (s) {
      var tr = el("tr");
      tr.appendChild(el("td", null, s.stationId));
      tr.appendChild(el("td", null, s.deviceType === "pc" ? "PC" : s.deviceType === "tab" ? "Tablet" : "Phone"));
      var on = el("td"); on.appendChild(el("span", "tag " + (s.isOnline ? "t-green" : "t-slate"), s.isOnline ? "Oo" : "Hindi")); tr.appendChild(on);
      tr.appendChild(el("td", "num", s.appVersion));
      tr.appendChild(el("td", null, s.state === "active" ? "May oras" : s.state === "locked" ? "Naka-lock" : "Walang session"));
      tr.appendChild(el("td", "r num", s.remaining == null ? "—" : hms(Math.max(0, s.remaining))));
      body.appendChild(tr);
    });
  }

  function load() {
    fetch("/api/health").then(function (r) { return r.json(); }).then(render)
      .catch(function () { $("hlSub").textContent = "Hindi makuha ang health info."; });
  }

  $("hlRefresh").addEventListener("click", load);
  $("hlReconnect").addEventListener("click", function () {
    post("/api/reconnect").then(function (res) { toast(res.ok, res.message); load(); });
  });
  $("hlLedOff").addEventListener("click", function () {
    post("/api/acceptor/led-off").then(function (res) { toast(res.ok, res.message); load(); });
  });
  $("hlExport").addEventListener("click", function () {
    var b = this; b.disabled = true; b.textContent = "Ine-export…";
    post("/api/diagnostics").then(function (res) { toast(res.ok, res.message); })
      .catch(function (e) { toast(false, e.message); })
      .then(function () { b.disabled = false; b.textContent = "Export diagnostics"; });
  });

  document.addEventListener("slotify:view", function (e) { if (e.detail === "health") load(); });
})();
