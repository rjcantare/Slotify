// Slotify web panel: live dashboard with station time actions (Phase 2 step 3).
// Data comes from /api/stream (one snapshot per second). Station names and
// versions arrive from devices on the LAN, so everything is rendered with
// textContent / attributes only, never innerHTML.
(function () {
  "use strict";

  var SVG = "http://www.w3.org/2000/svg";
  var RING_R = 19, RING_C = 2 * Math.PI * RING_R;
  var STATE = {
    use: ["Gamit", "t-green"], low: ["Paubos", "t-orange"], coin: ["Barya", "t-amber"],
    free: ["Bakante", "t-slate"], off: ["Offline", "t-slate"]
  };

  var last = null;          // latest snapshot
  var selected = null;      // selected unit id
  var stateFilter = "all", typeFilter = "all";
  var maxSeen = {};         // id -> largest remaining seen, for the ring

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }
  function icon(name, cls) {
    var s = document.createElementNS(SVG, "svg");
    if (cls) s.setAttribute("class", cls);
    s.setAttribute("aria-hidden", "true");
    var u = document.createElementNS(SVG, "use");
    u.setAttribute("href", "#" + name);
    s.appendChild(u);
    return s;
  }
  var peso = new Intl.NumberFormat("en-PH", { style: "currency", currency: "PHP", maximumFractionDigits: 0 });
  var timeFmt = new Intl.DateTimeFormat("en-PH", { hour: "numeric", minute: "2-digit" });
  var dateFmt = new Intl.DateTimeFormat("fil-PH", { weekday: "long", month: "short", day: "numeric" });

  function hms(sec) {
    sec = Math.max(0, sec | 0);
    var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60), s = sec % 60;
    return h + ":" + String(m).padStart(2, "0") + ":" + String(s).padStart(2, "0");
  }
  function ago(iso) {
    if (!iso) return "";
    var d = new Date(iso), mins = Math.round((Date.now() - d.getTime()) / 60000);
    if (mins < 1) return "ngayon lang";
    if (mins < 60) return mins + " min ago";
    var sameDay = d.toDateString() === new Date().toDateString();
    return (sameDay ? "" : "Kahapon ") + timeFmt.format(d);
  }
  function greeting() {
    var h = new Date().getHours();
    return h < 12 ? "Magandang umaga!" : h < 18 ? "Magandang hapon!" : "Magandang gabi!";
  }

  // ---------- Rendering ----------

  function ring(unit) {
    // Share of at least one hour, so a unit that is almost out shows an
    // almost-empty ring even right after the panel opens.
    var max = Math.max(maxSeen[unit.id] || 0, unit.remainingSeconds || 0, 3600);
    maxSeen[unit.id] = max;
    var pct = Math.min(1, (unit.remainingSeconds || 0) / max);
    var s = document.createElementNS(SVG, "svg");
    s.setAttribute("class", "ring");
    s.setAttribute("viewBox", "0 0 46 46");
    s.setAttribute("aria-hidden", "true");
    var tr = document.createElementNS(SVG, "circle");
    tr.setAttribute("class", "tr"); tr.setAttribute("cx", "23"); tr.setAttribute("cy", "23"); tr.setAttribute("r", String(RING_R));
    var pr = document.createElementNS(SVG, "circle");
    pr.setAttribute("class", "pr"); pr.setAttribute("cx", "23"); pr.setAttribute("cy", "23"); pr.setAttribute("r", String(RING_R));
    pr.setAttribute("stroke-dasharray", (RING_C * pct).toFixed(1) + " " + RING_C.toFixed(1));
    s.appendChild(tr); s.appendChild(pr);
    return s;
  }

  function unitCard(u) {
    var st = STATE[u.state] || STATE.off;
    var b = el("button", "unit u-" + u.state + (u.type === "tab" ? " u-tab" : "") + (u.id === selected ? " sel" : ""));
    b.type = "button";
    b.setAttribute("aria-pressed", u.id === selected ? "true" : "false");
    b.dataset.id = u.id;
    b.addEventListener("click", function () { if (selected !== u.id) { sheetMode = "actions"; transferPick = null; } selected = u.id; render(); });

    var hd = el("div", "hd");
    var dev = el("span", "dev"); dev.appendChild(icon(u.type === "pc" ? "i-pc" : u.type === "tab" ? "i-tablet" : "i-phone"));
    hd.appendChild(dev);
    hd.appendChild(el("span", "name", u.name));
    hd.appendChild(el("span", "tag " + st[1], st[0]));
    b.appendChild(hd);

    var body = el("div", "body"), txt = el("div");
    if (u.state === "coin") {
      body.appendChild(el("span", "coin", "₱"));
      txt.appendChild(el("div", "time", "Naghuhulog…"));
      txt.appendChild(el("div", "cap", "Bukas ang coin slot"));
    } else if (u.state === "free") {
      var lk = el("span", "lock"); lk.appendChild(icon("i-lock")); body.appendChild(lk);
      txt.appendChild(el("div", "time", "Naka-lock"));
      txt.appendChild(el("div", "cap", "Handa na"));
    } else if (u.state === "off") {
      var of = el("span", "lock"); of.appendChild(icon("i-off")); body.appendChild(of);
      txt.appendChild(el("div", "time", ago(u.lastSeenAtUtc) || "—"));
      txt.appendChild(el("div", "cap", "Huling nakita"));
    } else {
      body.appendChild(ring(u));
      txt.appendChild(el("div", "time num", hms(u.remainingSeconds)));
      txt.appendChild(el("div", "cap", "natitira"));
    }
    body.appendChild(txt);
    b.appendChild(body);
    return b;
  }

  // ---------- Action sheet ----------
  // Built once per (unit, mode, state); each tick only refreshes the numbers,
  // so typing in the amount box or picking a target isn't wiped every second.

  var sheetMode = "actions";   // "actions" | "transfer" | "clear"
  var sheetKey = "";
  var busy = false;
  var transferPick = null;

  function api(path, body) {
    return fetch(path, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" },
      body: JSON.stringify(body || {})
    }).then(function (r) {
      if (!r.ok) throw new Error("HTTP " + r.status);
      return r.json();
    });
  }

  function toast(ok, message) {
    var t = $("toast");
    t.textContent = "";
    t.className = "toast on " + (ok ? "ok" : "err");
    t.appendChild(el("span", "ic", ok ? "✓" : "!"));
    t.appendChild(el("span", null, message));
    clearTimeout(toast.timer);
    toast.timer = setTimeout(function () { t.className = "toast"; }, 6000);
  }

  function run(promise, after) {
    busy = true; sheetKey = ""; render();
    promise.then(function (res) { toast(res.ok, res.message); if (after) after(res); })
      .catch(function (e) { toast(false, "Hindi naabot ang server (" + e.message + ")."); })
      .then(function () { busy = false; sheetKey = ""; render(); });
  }

  function btn(cls, text, onClick, disabled) {
    var b = el("button", "btn " + cls, text);
    b.type = "button";
    b.disabled = !!disabled || busy;
    if (onClick) b.addEventListener("click", onClick);
    return b;
  }

  function actionRow(id, cls, items, op) {
    var row = el("div", "row" + (items.length === 3 ? " row3" : ""));
    items.forEach(function (it) {
      row.appendChild(btn(cls + (it[2] ? " " + it[2] : ""), it[0], function () {
        run(api("/api/units/" + encodeURIComponent(id) + "/" + op, { seconds: it[1] }));
      }));
    });
    return row;
  }

  function sheetHead(u) {
    var st = STATE[u.state] || STATE.off;
    var head = el("div", "head head-" + u.state);
    var info = el("div");
    var h2 = el("h2", null, u.name + " ");
    h2.appendChild(el("span", "tag " + st[1], st[0]));
    info.appendChild(h2);
    var running = u.state === "use" || u.state === "low";
    var big = el("div", "big num", running ? hms(u.remainingSeconds) : st[0]);
    big.id = "sheetBig";
    info.appendChild(big);
    info.appendChild(el("div", "meta",
      (u.type === "pc" ? "PC" : u.type === "tab" ? "Tablet" : "Phone") +
      (u.appVersion ? ", client v" + u.appVersion : "")));
    head.appendChild(info);
    return head;
  }

  function buildActions(bd, u) {
    var id = u.id;
    if (u.state === "off") {
      bd.appendChild(el("p", "hint-box", "Offline ang unit na ito. Buksan muna ang PC o tablet para magamit ang mga button."));
      return;
    }
    bd.appendChild(el("div", "lbl", "Dagdag oras"));
    bd.appendChild(actionRow(id, "add", [["+15m", 900], ["+30m", 1800], ["+1h", 3600, "pri"], ["+2h", 7200]], "add"));
    bd.appendChild(el("div", "lbl", "Bawas oras"));
    bd.appendChild(actionRow(id, "sub", [["−30m", 1800], ["−1h", 3600], ["−2h", 7200]], "remove"));

    var custom = el("div", "custom");
    var amount = el("input", "inp num");
    amount.type = "number"; amount.min = "1"; amount.value = "45"; amount.inputMode = "numeric";
    amount.setAttribute("aria-label", "Ilang oras o minuto"); amount.autocomplete = "off";
    var unit = el("select", "inp");
    unit.setAttribute("aria-label", "Unit ng oras");
    [["min", "min"], ["hr", "hr"]].forEach(function (o) { var op = el("option", null, o[1]); op.value = o[0]; unit.appendChild(op); });
    function secs() { var n = parseFloat(amount.value); return isFinite(n) ? Math.ceil(n * (unit.value === "hr" ? 3600 : 60)) : 0; }
    custom.appendChild(amount); custom.appendChild(unit);
    custom.appendChild(btn("add", "Idagdag", function () { run(api("/api/units/" + encodeURIComponent(id) + "/add", { seconds: secs() })); }));
    custom.appendChild(btn("sub", "Bawasan", function () { run(api("/api/units/" + encodeURIComponent(id) + "/remove", { seconds: secs() })); }));
    bd.appendChild(custom);

    bd.appendChild(el("div", "lbl", "Oras"));
    var isPc = u.type === "pc";
    var canMove = isPc && (u.state === "use" || u.state === "low");
    bd.appendChild(actBtn("t-amber", "Ilipat ang oras",
      !isPc ? "PC lang ang puwede" : canMove ? "Pumili ng PC na tatanggap" : "Walang oras na maililipat",
      function () { sheetMode = "transfer"; transferPick = null; sheetKey = ""; render(); }, !canMove));
    var hasTime = u.state === "use" || u.state === "low";
    bd.appendChild(actBtn("t-red", "I-clear ang oras", "Magla-lock ang unit",
      function () { sheetMode = "clear"; sheetKey = ""; render(); }, !hasTime));
  }

  function actBtn(tone, title, sub, onClick, disabled) {
    var b = el("button", "act");
    b.type = "button";
    b.disabled = !!disabled || busy;
    var ai = el("span", "ai " + tone, tone === "t-red" ? "✕" : "⇄");
    ai.setAttribute("aria-hidden", "true");
    b.appendChild(ai);
    var txt = el("span"); txt.appendChild(document.createTextNode(title)); txt.appendChild(el("small", null, sub));
    b.appendChild(txt);
    b.appendChild(el("span", "chev", "›"));
    b.addEventListener("click", onClick);
    return b;
  }

  function buildClear(bd, u) {
    var box = el("div", "confirm");
    box.appendChild(el("b", null, "I-clear ang oras ng " + u.name + "?"));
    box.appendChild(el("p", null, "Mawawala ang " + hms(u.remainingSeconds) + " na natitira at magla-lock agad ang unit."));
    var row = el("div", "confirm-row");
    row.appendChild(btn("ghost", "Huwag", function () { sheetMode = "actions"; sheetKey = ""; render(); }));
    row.appendChild(btn("danger fill", "Oo, i-clear", function () {
      run(api("/api/units/" + encodeURIComponent(u.id) + "/clear"), function () { sheetMode = "actions"; });
    }));
    box.appendChild(row);
    bd.appendChild(box);
  }

  function buildTransfer(bd, u) {
    var flow = el("div", "xflow");
    var a = el("div", "end"); a.appendChild(el("b", null, u.name)); a.appendChild(el("span", "num", hms(u.remainingSeconds)));
    var arrow = el("div", "arrow", "⇄"); arrow.setAttribute("aria-hidden", "true");
    var b = el("div", "end"); b.appendChild(el("b", "pick", transferPick || "?")); b.appendChild(el("span", null, "naka-lock"));
    flow.appendChild(a); flow.appendChild(arrow); flow.appendChild(b);
    bd.appendChild(flow);

    var list = el("div", "opts");
    list.appendChild(el("div", "muted", "Kinukuha ang listahan…"));
    bd.appendChild(list);

    var row = el("div", "confirm-row");
    row.appendChild(btn("ghost", "Cancel", function () { sheetMode = "actions"; sheetKey = ""; render(); }));
    var go = btn("pri", transferPick ? "Ilipat sa " + transferPick : "Pumili muna ng PC", function () {
      run(api("/api/units/" + encodeURIComponent(u.id) + "/transfer", { target: transferPick }), function (res) {
        if (res.ok) { sheetMode = "actions"; selected = transferPick; }
      });
    }, !transferPick);
    row.appendChild(go);
    bd.appendChild(row);

    fetch("/api/units/" + encodeURIComponent(u.id) + "/transfer").then(function (r) { return r.json(); }).then(function (ch) {
      list.textContent = "";
      if (!ch.canStart) list.appendChild(el("p", "hint-box", ch.reason));
      var ok = ch.options.filter(function (o) { return o.allowed; });
      var no = ch.options.filter(function (o) { return !o.allowed; });
      if (ok.length) list.appendChild(el("div", "lbl", "Puwedeng tumanggap"));
      ok.forEach(function (o) { list.appendChild(option(o, true)); });
      if (no.length) list.appendChild(el("div", "lbl", "Hindi puwede"));
      no.forEach(function (o) { list.appendChild(option(o, false)); });
    }).catch(function () { list.textContent = "Hindi makuha ang listahan."; });

    function option(o, allowed) {
      var b = el("button", "opt" + (allowed ? "" : " no") + (o.id === transferPick ? " on" : ""));
      b.type = "button";
      b.disabled = !allowed;
      b.setAttribute("aria-pressed", o.id === transferPick ? "true" : "false");
      var dev = el("span", "dev"); dev.appendChild(icon("i-pc")); b.appendChild(dev);
      b.appendChild(el("b", null, o.name));
      b.appendChild(el("span", "r", allowed ? "Bakante" : o.reason));
      if (allowed) b.addEventListener("click", function () { transferPick = o.id; sheetKey = ""; render(); });
      return b;
    }
  }

  function renderSheet(units) {
    var sheet = $("sheet");
    var u = units.filter(function (x) { return x.id === selected; })[0];
    var key = u ? [u.id, u.state, sheetMode, busy, transferPick].join("|") : "none";
    if (key === sheetKey) {
      // Same layout: only refresh the live time.
      var big = $("sheetBig");
      if (big && u && (u.state === "use" || u.state === "low")) big.textContent = hms(u.remainingSeconds);
      return;
    }
    sheetKey = key;
    sheet.textContent = "";
    if (!u) {
      sheetMode = "actions";
      sheet.appendChild(el("div", "none", "Pumili ng unit para makita ang detalye at mga action."));
      return;
    }
    sheet.appendChild(sheetHead(u));
    var bd = el("div", "bd");
    if (sheetMode === "clear" && (u.state === "use" || u.state === "low")) buildClear(bd, u);
    else if (sheetMode === "transfer" && u.type === "pc" && (u.state === "use" || u.state === "low")) buildTransfer(bd, u);
    else { sheetMode = "actions"; buildActions(bd, u); }
    sheet.appendChild(bd);
  }

  function render() {
    if (!last) return;
    var s = last, k = s.kpis, units = s.units;

    // Header + sidebar status
    $("greeting").textContent = greeting();
    $("subline").textContent = dateFmt.format(new Date()) + ", " + k.inUse + " sa " + k.total + " na unit ang ginagamit";
    $("version").textContent = "Server v" + s.server.version;
    $("serverState").textContent = s.server.brokerConnected ? "Online ang server" : "Offline ang broker";
    $("liveDot").className = s.server.brokerConnected ? "live" : "dot-off";
    $("serverMeta").textContent = (s.server.lanIp || "") + (s.server.backup ? "  ·  Backup: " + s.server.backup : "");
    $("coinText").textContent = s.server.coinBox === "online" ? "Coin box online"
      : s.server.coinBox === "offline" ? "Coin box offline" : "Walang coin box";

    // KPIs
    $("kSales").textContent = peso.format(k.salesTodayPesos);
    $("kSalesSub").textContent = k.lastCoinStation ? "Huling hulog: " + k.lastCoinStation + ", " + ago(k.lastCoinAtUtc) : "Wala pang hulog ngayong araw";
    $("kUse").textContent = String(k.inUse);
    $("kUse").appendChild(el("small", null, " / " + k.total));
    $("mUse").style.width = (k.total ? k.inUse / k.total * 100 : 0) + "%";
    $("mFree").style.width = (k.total ? k.free / k.total * 100 : 0) + "%";
    $("kUseSub").textContent = k.free + " bakante, " + k.offline + " offline";
    $("kDrops").textContent = String(k.coinDropsToday);
    $("kDropsSub").textContent = "mula sa coin box";
    $("kLow").textContent = String(k.lowTime);
    var low = units.filter(function (u) { return u.state === "low"; }).map(function (u) { return u.name; });
    $("kLowSub").textContent = low.length ? low.slice(0, 3).join(", ") : "wala pang 5 min";

    // Filters
    $("cAll").textContent = String(k.total);
    $("cUse").textContent = String(k.inUse);
    $("cFree").textContent = String(k.free);
    $("cOff").textContent = String(k.offline);

    var shown = units.filter(function (u) {
      var okState = stateFilter === "all" ||
        (stateFilter === "use" && (u.state === "use" || u.state === "low" || u.state === "coin")) ||
        (stateFilter === "free" && u.state === "free") ||
        (stateFilter === "off" && u.state === "off");
      return okState && (typeFilter === "all" || u.type === typeFilter);
    });

    var grid = $("grid");
    // Keep keyboard focus on the same unit across the 1 s re-render.
    var focusedId = document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.id : null;
    grid.textContent = "";
    if (units.length === 0) {
      var e = el("div", "empty");
      e.appendChild(el("b", null, "Wala pang unit na nakakonekta"));
      e.appendChild(document.createTextNode("Buksan ang Slotify client sa mga PC at tablet. Lalabas sila dito pag naka-connect na."));
      grid.appendChild(e);
    } else if (shown.length === 0) {
      grid.appendChild(el("div", "empty", "Walang unit na tugma sa filter."));
    } else {
      shown.forEach(function (u) { grid.appendChild(unitCard(u)); });
      if (focusedId) { var f = grid.querySelector("[data-id=\"" + CSS.escape(focusedId) + "\"]"); if (f) f.focus(); }
    }
    renderSheet(units);
  }

  // ---------- Filters ----------

  function wireSeg(groupId, attr, set) {
    var group = $(groupId);
    function pick(btn) {
      Array.prototype.forEach.call(group.children, function (c) { c.setAttribute("aria-pressed", c === btn ? "true" : "false"); });
      set(btn.getAttribute(attr));
      render();
    }
    Array.prototype.forEach.call(group.children, function (c) {
      c.addEventListener("click", function () { pick(c); });
      c.addEventListener("keydown", function (ev) { if (ev.key === "Enter" || ev.key === " ") { ev.preventDefault(); pick(c); } });
    });
  }
  wireSeg("stateFilter", "data-f", function (v) { stateFilter = v; });
  wireSeg("typeFilter", "data-t", function (v) { typeFilter = v; });

  // ---------- Theme ----------

  function currentTheme() {
    var t = document.documentElement.dataset.theme;
    if (t) return t;
    return window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
  }
  function paintThemeBtn() { $("themeBtn").textContent = currentTheme() === "dark" ? "☀ Light mode" : "☾ Dark mode"; }
  $("themeBtn").addEventListener("click", function () {
    var next = currentTheme() === "dark" ? "light" : "dark";
    document.documentElement.dataset.theme = next;
    try { localStorage.setItem("slotify-theme", next); } catch (e) { /* ignore */ }
    paintThemeBtn();
  });
  paintThemeBtn();

  // ---------- Live data ----------

  function connect() {
    var es = new EventSource("/api/stream");
    es.onmessage = function (ev) {
      $("banner").classList.remove("on");
      try { last = JSON.parse(ev.data); } catch (e) { return; }
      render();
    };
    es.onerror = function () { $("banner").classList.add("on"); };
  }
  connect();
})();
