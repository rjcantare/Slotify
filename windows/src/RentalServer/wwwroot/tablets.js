// Slotify web panel: "Tablet apps" page. App names and packages can come from
// a tablet's inventory, so all text goes in via textContent.
(function () {
  "use strict";

  var CAT = { games: "Games", browser: "Browser", video_social: "Video & social", tools: "Tools", other: "Iba pa" };
  var saved = [], draft = [], categories = [], importable = [];

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
  function clone(o) { return JSON.parse(JSON.stringify(o)); }
  function dirty() { return JSON.stringify(saved) !== JSON.stringify(draft); }
  function toast(ok, message) {
    var t = $("toast");
    t.textContent = "";
    t.className = "toast on " + (ok ? "ok" : "err");
    t.appendChild(el("span", "ic", ok ? "✓" : "!"));
    t.appendChild(el("span", null, message));
    setTimeout(function () { t.className = "toast"; }, 7000);
  }
  function post(path, body) {
    return fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: JSON.stringify(body) })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); });
  }

  function catSelect(value, onChange) {
    var s = el("select", "inp");
    s.setAttribute("aria-label", "Kategorya");
    categories.forEach(function (c) { var o = el("option", null, CAT[c] || c); o.value = c; s.appendChild(o); });
    s.value = value;
    s.addEventListener("change", function () { onChange(s.value); });
    return s;
  }
  function miniSwitch(label, checked, onChange) {
    var w = el("label", "mini-sw");
    var i = el("input", "switch"); i.type = "checkbox"; i.checked = checked;
    i.addEventListener("change", function () { onChange(i.checked); });
    w.appendChild(i); w.appendChild(document.createTextNode(label));
    return w;
  }

  function renderList() {
    var list = $("tabList");
    list.textContent = "";
    draft.forEach(function (a, idx) {
      var row = el("div", "tapp");
      var nm = el("div", "nm", a.displayName); nm.appendChild(el("span", "pk", a.packageName));
      row.appendChild(nm);
      row.appendChild(catSelect(a.category, function (v) { a.category = v; changed(); }));
      row.appendChild(miniSwitch("Ipakita", a.enabled, function (v) { a.enabled = v; changed(); }));
      row.appendChild(miniSwitch("Deep freeze", a.deepFreeze, function (v) { a.deepFreeze = v; changed(); }));
      var rm = el("button", "rm", "✕"); rm.type = "button";
      rm.setAttribute("aria-label", "Tanggalin ang " + a.displayName);
      rm.addEventListener("click", function () { draft.splice(idx, 1); renderList(); changed(); });
      row.appendChild(rm);
      list.appendChild(row);
    });
    if (!draft.length) list.appendChild(el("div", "empty-row", "Wala pang app. Mag-import mula sa tablet o magdagdag sa ibaba."));
    $("tabCount").textContent = draft.length + " app";
  }

  function renderImport(from) {
    var list = $("impList");
    list.textContent = "";
    var listed = {}; draft.forEach(function (a) { listed[a.packageName] = true; });
    var items = importable.filter(function (a) { return !listed[a.packageName]; });
    $("impFrom").textContent = from ? "galing sa " + from : "";
    if (!from) list.appendChild(el("div", "empty-row", "Wala pang tablet na nagpadala ng listahan ng apps. Buksan ang Slotify sa tablet."));
    else if (!items.length) list.appendChild(el("div", "empty-row", "Nasa listahan na lahat ng app ng tablet."));
    items.forEach(function (a) {
      var row = el("label", "tapp imp");
      var cb = el("input"); cb.type = "checkbox"; cb.checked = true; cb.dataset.pkg = a.packageName;
      cb.addEventListener("change", paintImportBtn);
      row.appendChild(cb);
      var nm = el("span", "nm", a.displayName); nm.appendChild(el("span", "pk", a.packageName));
      row.appendChild(nm);
      row.appendChild(el("span", "tag t-slate", CAT[a.category] || a.category));
      list.appendChild(row);
    });
    paintImportBtn();
  }
  function paintImportBtn() { $("impAdd").disabled = !document.querySelector("#impList input:checked"); }

  function changed() {
    $("tabSave").disabled = !dirty() || draft.length === 0;
    $("tabSub").textContent = dirty() ? "May hindi pa naka-save na pagbabago" : "Mga app na puwedeng buksan ng customer sa tablet";
  }

  $("impAdd").addEventListener("click", function () {
    document.querySelectorAll("#impList input:checked").forEach(function (cb) {
      var a = importable.filter(function (x) { return x.packageName === cb.dataset.pkg; })[0];
      if (a) draft.push(clone(a));
    });
    renderList(); renderImport($("impFrom").textContent.replace("galing sa ", "")); changed();
  });
  $("tabAdd").addEventListener("submit", function (e) {
    e.preventDefault();
    var name = $("tabAddName").value.trim(), pkg = $("tabAddPkg").value.trim();
    $("tabErr").hidden = true;
    if (!name || !/^[A-Za-z][\w]*(\.[A-Za-z][\w]*)+$/.test(pkg)) {
      $("tabErr").hidden = false;
      $("tabErr").textContent = "Lagyan ng pangalan at tamang Android package (hal. com.example.app).";
      return;
    }
    if (draft.some(function (a) { return a.packageName === pkg; })) {
      $("tabErr").hidden = false; $("tabErr").textContent = "Nasa listahan na ang " + pkg + "."; return;
    }
    draft.push({ displayName: name, packageName: pkg, enabled: true, deepFreeze: true, sortOrder: draft.length, category: "other" });
    $("tabAddName").value = ""; $("tabAddPkg").value = "";
    renderList(); changed();
  });
  $("tabReset").addEventListener("click", function () { draft = clone(saved); renderList(); changed(); });
  $("tabSave").addEventListener("click", function () {
    var btn = this;
    btn.disabled = true;
    post("/api/tablet-apps", { apps: draft }).then(function (res) {
      toast(res.ok, res.message);
      $("tabErr").hidden = res.ok;
      if (res.ok) saved = clone(draft); else $("tabErr").textContent = res.message;
    }).catch(function (e) { toast(false, "Hindi na-save: " + e.message); }).then(changed);
  });

  $("passForm").addEventListener("submit", function (e) {
    e.preventDefault();
    var p1 = $("pass1").value, p2 = $("pass2").value, err = $("passErr");
    err.hidden = true;
    if (p1.length < 6) { err.hidden = false; err.textContent = "Dapat 6 na character o higit pa."; return; }
    if (p1 !== p2) { err.hidden = false; err.textContent = "Hindi magkapareho ang dalawang password."; return; }
    post("/api/tablet-admin/password", { password: p1 }).then(function (res) {
      toast(res.ok, res.message);
      if (res.ok) { $("pass1").value = ""; $("pass2").value = ""; } else { err.hidden = false; err.textContent = res.message; }
    }).catch(function (x) { toast(false, "Hindi napalitan: " + x.message); });
  });

  window.addEventListener("beforeunload", function (e) { if (dirty()) { e.preventDefault(); e.returnValue = ""; } });

  document.addEventListener("slotify:view", function (e) {
    if (e.detail !== "tablets" || dirty()) return;
    fetch("/api/tablet-apps").then(function (r) { return r.json(); }).then(function (d) {
      categories = d.categories;
      importable = d.importable;
      saved = d.apps; draft = clone(saved);
      renderList(); renderImport(d.importFrom); changed();
    });
  });
})();
