// Slotify web panel: "Phone access" page (server PC only). Phone names are
// typed on phones, so all text goes in via textContent.
(function () {
  "use strict";

  if (document.documentElement.classList.contains("is-phone")) return;

  var state = null, codeTimer = null, onPage = false;

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
  function toast(ok, message) {
    var t = $("toast");
    t.textContent = "";
    t.className = "toast on " + (ok ? "ok" : "err");
    t.appendChild(el("span", "ic", ok ? "✓" : "!"));
    t.appendChild(el("span", null, message));
    clearTimeout(toast.timer);
    toast.timer = setTimeout(function () { t.className = "toast"; }, 7000);
  }
  function post(path, body) {
    return fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: JSON.stringify(body || {}) })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); });
  }
  function when(iso) {
    if (!iso) return "never";
    var d = new Date(iso);
    return d.toLocaleDateString(undefined, { month: "short", day: "numeric" }) + ", " + d.toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" });
  }

  function load() {
    return fetch("/api/phone", { cache: "no-store" })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); })
      .then(render)
      .catch(function (e) { toast(false, "Couldn't load phone access (" + e.message + ")."); });
  }

  function render(s) {
    state = s;
    $("phEnabled").checked = s.enabled;
    var st = $("phState");
    st.textContent = s.enabled ? (s.phoneUrl ? "On" : "On, not reachable") : "Off";
    st.className = "tag " + (s.enabled ? (s.phoneUrl ? "t-green" : "t-orange") : "t-slate");

    var locked = s.lockedUntilUtc
      ? "Phones are locked out until " + new Date(s.lockedUntilUtc).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" }) +
        " after too many wrong PINs or codes. Saving a new PIN unlocks them now."
      : null;
    var warn = [s.blockedReason, locked].filter(Boolean).join(" ");
    $("phBlocked").hidden = !warn;
    $("phBlocked").textContent = warn;
    $("phAddrRow").hidden = !s.phoneUrl;
    $("phAddr").textContent = s.phoneUrl || "";

    $("phPinTitle").textContent = s.pinSet ? "Change owner PIN" : "Set an owner PIN";
    if (!s.pinSet) $("phEnabled").title = "Set an owner PIN first";
    else $("phEnabled").removeAttribute("title");

    document.querySelectorAll("[data-perm]").forEach(function (i) { i.checked = !!s.permissions[i.dataset.perm]; });

    var list = $("phList");
    list.textContent = "";
    s.phones.forEach(function (p) {
      var row = el("div", "ph-row");
      var nm = el("div", "nm", p.name);
      nm.appendChild(el("small", null, "Paired " + when(p.createdUtc) + " · last sign-in " + when(p.lastUsedUtc)));
      row.appendChild(nm);
      var rm = el("button", "btn sm danger", "Remove"); rm.type = "button";
      rm.addEventListener("click", function () {
        post("/api/phone/remove", { id: p.id }).then(function (res) { toast(res.ok, res.message); load(); });
      });
      row.appendChild(rm);
      list.appendChild(row);
    });
    if (!s.phones.length) list.appendChild(el("div", "empty-row", "No phones yet."));
    $("phRemoveAll").hidden = s.phones.length < 2;

    $("phMakeCode").disabled = !s.enabled || !s.phoneUrl;
    showCode(s.pairing ? s.pairing.code : null, s.pairing ? s.pairing.expiresUtc : null);
  }

  function showCode(code, expiresIso) {
    clearInterval(codeTimer);
    var box = $("phCode"), left = $("phCodeLeft");
    if (!code) {
      box.textContent = "— — —"; box.className = "ph-code off"; left.innerHTML = "&nbsp;";
      return;
    }
    box.textContent = code.slice(0, 3) + " " + code.slice(3);
    box.className = "ph-code";
    var end = new Date(expiresIso).getTime();
    function tick() {
      var sec = Math.round((end - Date.now()) / 1000);
      if (sec <= 0) { clearInterval(codeTimer); showCode(null); left.textContent = "The code expired. Make a new one."; return; }
      left.textContent = "Works once, for " + Math.floor(sec / 60) + ":" + String(sec % 60).padStart(2, "0") + " more";
    }
    tick();
    codeTimer = setInterval(tick, 1000);
  }

  $("phEnabled").addEventListener("change", function () {
    var want = this.checked;
    if (want && state && !state.pinSet) {
      this.checked = false;
      toast(false, "Set an owner PIN first.");
      $("phPin1").focus();
      return;
    }
    post("/api/phone/enable", { enabled: want }).then(function (res) {
      toast(res.ok, res.message);
      // The phone listener restarts in the background; read the result a bit later.
      setTimeout(load, 1500);
    }).catch(function (e) { toast(false, "Couldn't save (" + e.message + ")."); load(); });
  });

  document.querySelectorAll("[data-perm]").forEach(function (i) {
    i.addEventListener("change", function () {
      var p = {};
      document.querySelectorAll("[data-perm]").forEach(function (x) { p[x.dataset.perm] = x.checked; });
      post("/api/phone/permissions", p).then(function (res) { toast(res.ok, res.message); load(); });
    });
  });

  $("phPinForm").addEventListener("submit", function (ev) {
    ev.preventDefault();
    var a = $("phPin1").value, b = $("phPin2").value, err = $("phPinErr");
    err.hidden = true;
    var msg = !/^[0-9]{6,12}$/.test(a) ? "Use 6 to 12 digits." : a !== b ? "The two PINs don't match." : null;
    if (msg) { err.textContent = msg; err.hidden = false; return; }
    post("/api/phone/pin", { pin: a }).then(function (res) {
      if (!res.ok) { err.textContent = res.message; err.hidden = false; return; }
      $("phPin1").value = ""; $("phPin2").value = "";
      toast(true, res.message);
      load();
    }).catch(function (e) { err.textContent = "Couldn't save (" + e.message + ")."; err.hidden = false; });
  });

  $("phMakeCode").addEventListener("click", function () {
    post("/api/phone/pair-code").then(function (res) {
      if (!res.ok) { toast(false, res.message); return; }
      showCode(res.code, res.expiresUtc);
      if (res.url) { $("phAddr").textContent = res.url; $("phAddrRow").hidden = false; }
    });
  });

  $("phRemoveAll").addEventListener("click", function () {
    var dlg = $("confirmDlg");
    $("confirmTitle").textContent = "Remove all phones?";
    $("confirmText").textContent = "Every phone is signed out and must pair again.";
    $("confirmOk").textContent = "Yes, remove all";
    dlg.returnValue = "";
    dlg.onclose = function () {
      dlg.onclose = null;
      if (dlg.returnValue === "yes") post("/api/phone/remove-all").then(function (res) { toast(res.ok, res.message); load(); });
    };
    dlg.showModal();
  });

  // Refresh the list now and then while the page is open (new pairings, sign-ins).
  setInterval(function () { if (onPage) load(); }, 10000);
  document.addEventListener("slotify:view", function (e) {
    onPage = e.detail === "phone";
    if (onPage) load(); else clearInterval(codeTimer);
  });
})();
