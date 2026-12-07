// Slotify web panel: "PC & coin slot policy" page.
(function () {
  "use strict";

  var saved = null;

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }

  function read() {
    return {
      autoCloseOnLockEnabled: $("polAutoClose").checked,
      idleShutdownEnabled: $("polIdle").checked,
      idleShutdownMinutes: parseInt($("polIdleMin").value, 10) || 0,
      abuseEnabled: $("polAbuse").checked,
      maxEmptyClaims: parseInt($("polMax").value, 10) || 0,
      banMinutes: parseInt($("polBan").value, 10) || 0
    };
  }
  function paint(p) {
    $("polAutoClose").checked = p.autoCloseOnLockEnabled;
    $("polIdle").checked = p.idleShutdownEnabled;
    $("polIdleMin").value = p.idleShutdownMinutes;
    $("polAbuse").checked = p.abuseEnabled;
    $("polMax").value = p.maxEmptyClaims;
    $("polBan").value = p.banMinutes;
    changed();
  }
  function dirty() { return saved && JSON.stringify(saved) !== JSON.stringify(read()); }

  function changed() {
    var p = read();
    $("polIdleRow").classList.toggle("off", !p.idleShutdownEnabled);
    $("polMaxRow").classList.toggle("off", !p.abuseEnabled);
    $("polBanRow").classList.toggle("off", !p.abuseEnabled);
    var errs = [];
    if (p.idleShutdownEnabled && p.idleShutdownMinutes < 1) errs.push("Set the minutes before shutting down.");
    if (p.abuseEnabled && (p.maxEmptyClaims < 1 || p.banMinutes < 1)) errs.push("Set the count and minutes for the coin slot block.");
    $("polErr").hidden = errs.length === 0;
    $("polErr").textContent = errs.join(" ");
    $("polSave").disabled = !dirty() || errs.length > 0;
    $("polSub").textContent = dirty() ? "You have unsaved changes" : "What PCs do when time runs out, and coin slot protection";
  }

  ["polAutoClose", "polIdle", "polIdleMin", "polAbuse", "polMax", "polBan"].forEach(function (id) {
    $(id).addEventListener("input", changed);
    $(id).addEventListener("change", changed);
  });
  $("polReset").addEventListener("click", function () { if (saved) paint(saved); });
  $("polSave").addEventListener("click", function () {
    var btn = this, body = read();
    btn.disabled = true;
    fetch("/api/policy", { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: JSON.stringify(body) })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); })
      .then(function (res) {
        if (res.ok) saved = body;
        var t = $("toast");
        t.textContent = "";
        t.className = "toast on " + (res.ok ? "ok" : "err");
        t.appendChild(el("span", "ic", res.ok ? "✓" : "!"));
        t.appendChild(el("span", null, res.message));
        setTimeout(function () { t.className = "toast"; }, 7000);
      })
      .catch(function (e) { $("polErr").hidden = false; $("polErr").textContent = "Not saved: " + e.message; })
      .then(changed);
  });
  window.addEventListener("beforeunload", function (e) { if (dirty()) { e.preventDefault(); e.returnValue = ""; } });

  document.addEventListener("slotify:view", function (e) {
    if (e.detail !== "policy" || dirty()) return;
    fetch("/api/policy").then(function (r) { return r.json(); }).then(function (p) { saved = p; paint(p); });
  });
})();

// ---------- Closing time (separate setting, separate save) ----------
(function () {
  "use strict";
  var saved = null;
  function $(id) { return document.getElementById(id); }
  function read() { return { enabled: $("closeOn").checked, closing: $("closeAt").value, opening: $("openAt").value }; }
  function dirty() { return saved && JSON.stringify(saved) !== JSON.stringify(read()); }
  function changed() {
    var c = read();
    $("closeAtRow").classList.toggle("off", !c.enabled);
    $("openAtRow").classList.toggle("off", !c.enabled);
    var bad = c.enabled && (!c.closing || !c.opening || c.closing === c.opening);
    $("closeHint").textContent = bad ? "Set both times, and they can't be the same." : dirty() ? "Unsaved changes" : "";
    $("closeSave").disabled = !dirty() || bad;
    $("closeState").textContent = saved && saved.enabled ? "On, closes " + saved.closing : "Off";
    $("closeState").className = "tag " + (saved && saved.enabled ? "t-amber" : "t-slate");
  }
  ["closeOn", "closeAt", "openAt"].forEach(function (id) { $(id).addEventListener("input", changed); $(id).addEventListener("change", changed); });
  $("closeForm").addEventListener("submit", function (e) {
    e.preventDefault();
    var body = read(), btn = $("closeSave");
    btn.disabled = true;
    fetch("/api/closing", { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: JSON.stringify(body) })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); })
      .then(function (res) {
        if (res.ok) saved = body;
        var t = $("toast"); t.textContent = "";
        t.className = "toast on " + (res.ok ? "ok" : "err");
        var ic = document.createElement("span"); ic.className = "ic"; ic.textContent = res.ok ? "✓" : "!"; t.appendChild(ic);
        var tx = document.createElement("span"); tx.textContent = res.message; t.appendChild(tx);
        setTimeout(function () { t.className = "toast"; }, 7000);
      })
      .catch(function (err) { $("closeHint").textContent = "Not saved: " + err.message; })
      .then(changed);
  });
  window.addEventListener("beforeunload", function (e) { if (dirty()) { e.preventDefault(); e.returnValue = ""; } });
  document.addEventListener("slotify:view", function (e) {
    if (e.detail !== "policy" || dirty()) return;
    fetch("/api/closing").then(function (r) { return r.json(); }).then(function (c) {
      saved = { enabled: c.enabled, closing: c.closing, opening: c.opening };
      $("closeOn").checked = c.enabled; $("closeAt").value = c.closing; $("openAt").value = c.opening;
      changed();
    });
  });
})();
