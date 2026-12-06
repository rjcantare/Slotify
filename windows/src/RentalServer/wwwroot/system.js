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
      badge.className = "tag tag-gold"; badge.textContent = "May bagong update";
      ver.textContent = "v" + u.available;
      sub.textContent = "Naka-install: v" + u.current + ", " + u.sizeMb + " MB";
    } else if (u.state === "UpToDate") {
      badge.className = "tag t-green"; badge.textContent = "Pinakabago na";
      ver.textContent = "v" + u.current; sub.textContent = "Walang bagong update";
    } else {
      badge.className = "tag t-slate"; badge.textContent = "Walang update info";
      ver.textContent = "v" + u.current; sub.textContent = "Hindi pa naipapadala ang update list sa broker";
    }

    var warn = $("updWarn");
    warn.textContent = "";
    warn.hidden = !(available && u.active.length);
    if (available && u.active.length) {
      warn.appendChild(el("b", null, u.active.length + " unit ang may oras ngayon. "));
      warn.appendChild(document.createTextNode(
        "Tuloy ang countdown sa mga PC, pero hihinto saglit ang barya at mga button habang nagre-restart ang server (" +
        u.active.slice(0, 4).map(function (s) { return s.stationId + " " + hm(s.remainingSeconds); }).join(", ") + ")."));
    }
    paintInstall();
  }

  function paintInstall() {
    var b = $("updInstall");
    b.textContent = confirmStep ? "Oo, i-update na ngayon" : "I-update ngayon";
    b.className = confirmStep ? "btn danger fill" : "btn pri";
  }

  function checkUpdate() {
    $("updCheck").disabled = true;
    fetch("/api/update").then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
      .then(renderUpdate)
      .catch(function () { $("updBadge").textContent = "Hindi makatingin ng update"; })
      .then(function () { $("updCheck").disabled = false; });
  }

  $("updCheck").addEventListener("click", function () { confirmStep = false; checkUpdate(); });
  $("updInstall").addEventListener("click", function () {
    if (!confirmStep) { confirmStep = true; paintInstall(); return; }
    var b = this;
    b.disabled = true;
    $("updNote").textContent = "Dina-download at bine-verify… Kung may Windows prompt sa server PC, pindutin ang Yes.";
    post("/api/update").then(function (res) {
      toast(res.ok, res.message);
      if (res.ok) $("updNote").textContent = "Nagre-restart ang server. Babalik ang page pag online na ulit.";
      else { confirmStep = false; paintInstall(); b.disabled = false; }
    }).catch(function (e) { toast(false, "Hindi natapos: " + e.message); b.disabled = false; });
  });

  // ---------- Backup ----------

  function renderBackups(d) {
    $("bkLast").textContent = d.running ? "Tumatakbo…" : (d.items[0] ? d.items[0].createdLocal : (d.last || "Wala pa"));
    var badge = $("bkBadge");
    badge.textContent = d.running ? "Tumatakbo" : d.items.length ? "OK" : "Wala pa";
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
      var tr = el("tr"), td = el("td", "muted", "Wala pang backup."); td.colSpan = 2; tr.appendChild(td); body.appendChild(tr);
    }
  }
  function loadBackups() {
    fetch("/api/backups").then(function (r) { return r.json(); }).then(renderBackups).catch(function () {});
  }
  $("bkRun").addEventListener("click", function () {
    this.disabled = true;
    $("bkLast").textContent = "Tumatakbo…";
    post("/api/backups").then(function (res) { toast(res.ok, res.message); })
      .catch(function (e) { toast(false, "Hindi natapos: " + e.message); })
      .then(loadBackups);
  });
  $("bkOpen").addEventListener("click", function () {
    post("/api/backups/open-folder").then(function (res) { toast(res.ok, res.message); });
  });

  document.addEventListener("slotify:view", function (e) {
    if (e.detail === "system") { confirmStep = false; checkUpdate(); loadBackups(); }
  });
  // Light the sidebar dot early if an update is waiting.
  setTimeout(checkUpdate, 3000);
})();
