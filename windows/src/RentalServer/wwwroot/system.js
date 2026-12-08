// Slotify web panel: "Backup & updates" page.
(function () {
  "use strict";

  var confirmStep = false, lastUpdate = null;

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }
  function post(path) {
    return fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: "{}" })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); });
  }
  function toast(ok, message) {
    var t = $("toast");
    t.textContent = "";
    t.className = "toast on " + (ok ? "ok" : "err");
    t.appendChild(el("span", "ic", ok ? "✓" : "!"));
    t.appendChild(el("span", null, message));
    clearTimeout(toast.timer);
    toast.timer = setTimeout(function () { t.className = "toast"; }, 7000);
  }
  function mb(bytes) { return (bytes / 1048576).toFixed(1) + " MB"; }
  function hm(sec) { var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60); return h ? h + "h " + m + "m" : m + "m"; }

  // ---------- Update ----------

  function renderUpdate(u) {
    lastUpdate = u;
    var badge = $("updBadge"), ver = $("updVersion"), sub = $("updSub");
    var available = u.state === "Available";
    $("updateDot").hidden = !available;
    $("updInstall").hidden = !available;
    if (available) {
      badge.className = "tag tag-gold"; badge.textContent = "Update available";
      ver.textContent = "v" + u.available;
      sub.textContent = "Installed: v" + u.current + ", " + u.sizeMb + " MB";
    } else if (u.state === "UpToDate") {
      badge.className = "tag t-green"; badge.textContent = "Up to date";
      ver.textContent = "v" + u.current; sub.textContent = "No new update";
    } else {
      badge.className = "tag t-slate"; badge.textContent = "No update info";
      ver.textContent = "v" + u.current; sub.textContent = "The update list hasn't reached the broker yet";
    }

    var warn = $("updWarn");
    warn.textContent = "";
    warn.hidden = !(available && u.active.length);
    if (available && u.active.length) {
      warn.appendChild(el("b", null, u.active.length + " units have time right now. "));
      warn.appendChild(document.createTextNode(
        "PCs keep counting down, but coins and buttons pause briefly while the server restarts (" +
        u.active.slice(0, 4).map(function (s) { return s.stationId + " " + hm(s.remainingSeconds); }).join(", ") + ")."));
    }
    paintInstall();
  }

  function paintInstall() {
    var b = $("updInstall");
    b.textContent = confirmStep ? "Yes, update now" : "Update now";
    b.className = confirmStep ? "btn danger fill" : "btn pri";
  }

  function checkUpdate() {
    $("updCheck").disabled = true;
    fetch("/api/update").then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
      .then(renderUpdate)
      .catch(function () { $("updBadge").textContent = "Couldn't check for updates"; })
      .then(function () { $("updCheck").disabled = false; });
  }

  $("updCheck").addEventListener("click", function () { confirmStep = false; checkUpdate(); });
  $("updInstall").addEventListener("click", function () {
    if (!confirmStep) { confirmStep = true; paintInstall(); return; }
    var b = this;
    b.disabled = true;
    $("updNote").textContent = "Downloading and verifying… If Windows asks on the server PC, click Yes.";
    post("/api/update").then(function (res) {
      toast(res.ok, res.message);
      if (res.ok) $("updNote").textContent = "The server is restarting. This page comes back when it's online again.";
      else { confirmStep = false; paintInstall(); b.disabled = false; }
    }).catch(function (e) { toast(false, "Didn't finish: " + e.message); b.disabled = false; });
  });

  // ---------- Backup ----------

  function renderBackups(d) {
    $("bkLast").textContent = d.running ? "Running…" : (d.items[0] ? d.items[0].createdLocal : (d.last || "None yet"));
    var badge = $("bkBadge");
    badge.textContent = d.running ? "Running" : d.items.length ? "OK" : "None yet";
    badge.className = "tag " + (d.items.length || d.running ? "t-green" : "t-amber");
    $("bkRun").disabled = d.running;
    var body = $("bkRows");
    body.textContent = "";
    d.items.forEach(function (it) {
      var tr = el("tr");
      tr.appendChild(el("td", "num", it.createdLocal));
      tr.appendChild(el("td", "r num", mb(it.sizeBytes)));
      body.appendChild(tr);
    });
    if (!d.items.length) {
      var tr = el("tr"), td = el("td", "muted", "No backups yet."); td.colSpan = 2; tr.appendChild(td); body.appendChild(tr);
    }
  }
  function loadBackups() {
    fetch("/api/backups").then(function (r) { return r.json(); }).then(renderBackups).catch(function () {});
  }
  $("bkRun").addEventListener("click", function () {
    this.disabled = true;
    $("bkLast").textContent = "Running…";
    post("/api/backups").then(function (res) { toast(res.ok, res.message); })
      .catch(function (e) { toast(false, "Didn't finish: " + e.message); })
      .then(loadBackups);
  });
  $("bkOpen").addEventListener("click", function () {
    post("/api/backups/open-folder").then(function (res) { toast(res.ok, res.message); });
  });

  document.addEventListener("slotify:view", function (e) {
    if (e.detail === "system") { confirmStep = false; checkUpdate(); loadBackups(); }
  });
  // Light the sidebar dot early if an update is waiting.
  if (!document.documentElement.classList.contains("is-phone")) setTimeout(checkUpdate, 3000);
})();
