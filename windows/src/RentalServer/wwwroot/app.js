// Slotify web panel: live dashboard with station time actions (Phase 2 step 3).
// Data comes from /api/stream (one snapshot per second). Station names and
// versions arrive from devices on the LAN, so everything is rendered with
// textContent / attributes only, never innerHTML.
(function () {
  "use strict";

  var SVG = "http://www.w3.org/2000/svg";
  var RING_R = 19, RING_C = 2 * Math.PI * RING_R;
  var STATE = {
    use: ["In use", "t-green"], low: ["Low", "t-orange"], coin: ["Coin", "t-amber"],
    free: ["Free", "t-slate"], off: ["Offline", "t-slate"]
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
  var dateFmt = new Intl.DateTimeFormat("en-PH", { weekday: "long", month: "short", day: "numeric" });

  function hms(sec) {
    sec = Math.max(0, sec | 0);
    var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60), s = sec % 60;
    return h + ":" + String(m).padStart(2, "0") + ":" + String(s).padStart(2, "0");
  }
  function ago(iso) {
    if (!iso) return "";
    var d = new Date(iso), mins = Math.round((Date.now() - d.getTime()) / 60000);
    if (mins < 1) return "just now";
    if (mins < 60) return mins + " min ago";
    var sameDay = d.toDateString() === new Date().toDateString();
    return (sameDay ? "" : "Yesterday ") + timeFmt.format(d);
  }
  function greeting() {
    var h = new Date().getHours();
    return h < 12 ? "Good morning!" : h < 18 ? "Good afternoon!" : "Good evening!";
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
    var isSel = u.id === selected || picked.indexOf(u.id) >= 0;
    var b = el("button", "unit u-" + u.state + (u.type === "tab" ? " u-tab" : "") + (isSel ? " sel" : ""));
    b.type = "button";
    b.setAttribute("aria-pressed", isSel ? "true" : "false");
    b.dataset.id = u.id;
    b.addEventListener("click", function (ev) {
      // Ctrl/Shift-click (or "Select multiple" on touch) picks several units,
      // like Ctrl-click in the old window.
      if (ev.ctrlKey || ev.metaKey || ev.shiftKey || pickMode) togglePick(u.id);
      else {
        picked = [];
        if (selected !== u.id) { sheetMode = "actions"; transferPick = null; }
        selected = u.id;
      }
      render();
    });

    var hd = el("div", "hd");
    var dev = el("span", "dev"); dev.appendChild(icon(u.type === "pc" ? "i-pc" : u.type === "tab" ? "i-tablet" : "i-phone"));
    hd.appendChild(dev);
    hd.appendChild(el("span", "name", u.name));
    hd.appendChild(el("span", "tag " + st[1], st[0]));
    b.appendChild(hd);

    var body = el("div", "body"), txt = el("div");
    if (u.state === "coin") {
      body.appendChild(el("span", "coin", "₱"));
      txt.appendChild(el("div", "time", "Inserting…"));
      txt.appendChild(el("div", "cap", "Coin slot open"));
    } else if (u.state === "free") {
      var lk = el("span", "lock"); lk.appendChild(icon("i-lock")); body.appendChild(lk);
      txt.appendChild(el("div", "time", "Locked"));
      txt.appendChild(el("div", "cap", "Ready"));
    } else if (u.state === "off") {
      var of = el("span", "lock"); of.appendChild(icon("i-off")); body.appendChild(of);
      txt.appendChild(el("div", "time", ago(u.lastSeenAtUtc) || "—"));
      txt.appendChild(el("div", "cap", "Last seen"));
    } else {
      body.appendChild(ring(u));
      txt.appendChild(el("div", "time num", hms(u.remainingSeconds)));
      txt.appendChild(u.endsAfterClosing ? el("div", "cap warn-text", "past closing") : el("div", "cap", "left"));
    }
    body.appendChild(txt);
    b.appendChild(body);
    return b;
  }

  // ---------- Action sheet ----------
  // Built once per (unit, mode, state); each tick only refreshes the numbers,
  // so typing in the amount box or picking a target isn't wiped every second.

  var sheetMode = "actions";   // "actions" | "transfer" | "clear" | "confirm"
  var sheetKey = "";
  var busy = false;
  var transferPick = null;
  var picked = [];             // several units picked (2+ means batch mode)
  var pickMode = false;        // touch-friendly "Select multiple"
  var pending = null;          // { title, text, ok, danger, run } for sheetMode "confirm"

  function togglePick(id) {
    if (!picked.length && selected) picked = [selected];
    var i = picked.indexOf(id);
    if (i >= 0) picked.splice(i, 1); else picked.push(id);
    sheetMode = "actions"; transferPick = null;
    if (picked.length === 1) { selected = picked[0]; picked = []; }
    else if (!picked.length) selected = null;
  }

  function ask(title, text, okLabel, danger, runFn) {
    pending = { title: title, text: text, ok: okLabel, danger: danger, run: runFn };
    sheetMode = "confirm"; sheetKey = ""; render();
  }

  function buildConfirm(bd) {
    var box = el("div", "confirm" + (pending.danger ? "" : " soft"));
    box.appendChild(el("b", null, pending.title));
    box.appendChild(el("p", null, pending.text));
    var row = el("div", "confirm-row");
    row.appendChild(btn("ghost", "Cancel", function () { sheetMode = "actions"; pending = null; sheetKey = ""; render(); }));
    var p = pending;
    row.appendChild(btn(p.danger ? "danger fill" : "pri", p.ok, function () {
      run(p.run(), function () { sheetMode = "actions"; pending = null; });
    }));
    box.appendChild(row);
    bd.appendChild(box);
  }

  // Restart / reboot / shut down / open as admin, for one unit or several.
  function controlButtons(bd, ids, units) {
    var allOnline = units.every(function (u) { return u.state !== "off"; });
    var allPc = units.every(function (u) { return u.type === "pc"; });
    var names = units.map(function (u) { return u.name; }).join(", ");
    if (!allOnline) return;
    if (!can("restartApp") && !can("powerPc") && !can("owner")) return;
    bd.appendChild(el("div", "lbl", units.length > 1 ? "Remote control" : (allPc ? "PC" : "Unit")));
    var mini = el("div", "mini");
    if (can("restartApp")) mini.appendChild(btn("", "↻ Restart app", function () {
      ask("Restart the Slotify app on " + names + "?", "The session pauses briefly while the app reconnects.", "Yes, restart", false,
        function () { return api("/api/units/command", { ids: ids, op: "restart" }); });
    }));
    if (can("powerPc")) mini.appendChild(btn("danger", "Reboot", function () {
      ask("Reboot " + names + "?", "Windows restarts in 5 seconds. Any running time is interrupted.", "Yes, reboot", true,
        function () { return api("/api/units/command", { ids: ids, op: "reboot" }); });
    }, !allPc));
    if (can("powerPc")) mini.appendChild(btn("danger", "Shut down", function () {
      ask("Shut down " + names + "?", "The PC turns off in 5 seconds. Any running time is interrupted.", "Yes, shut down", true,
        function () { return api("/api/units/command", { ids: ids, op: "shutdown" }); });
    }, !allPc));
    if (mini.childNodes.length) bd.appendChild(mini);
    if (units.length === 1 && can("owner")) {
      var u = units[0];
      bd.appendChild(actBtn("t-violet", "Open as admin",
        u.type === "tab" ? "Maintenance mode on the tablet" : "Opens the client on the server PC (maintenance)",
        function () { run(api("/api/units/" + encodeURIComponent(u.id) + "/open-admin")); }, false));
    }
  }

  function buildMulti(bd, units) {
    var ids = units.map(function (u) { return u.id; });
    var online = units.filter(function (u) { return u.state !== "off"; });
    var withTime = units.filter(function (u) { return u.state === "use" || u.state === "low"; });
    if (online.length && can("addRemoveTime")) {
      bd.appendChild(el("div", "lbl", "Add time to all"));
      var addRow = el("div", "row");
      [["+15m", 900], ["+30m", 1800], ["+1h", 3600], ["+2h", 7200]].forEach(function (it) {
        addRow.appendChild(btn("add", it[0], function () { run(api("/api/units/batch", { ids: ids, op: "add", seconds: it[1] })); }));
      });
      bd.appendChild(addRow);
      bd.appendChild(el("div", "lbl", "Remove time from all"));
      var subRow = el("div", "row row3");
      [["−30m", 1800], ["−1h", 3600], ["−2h", 7200]].forEach(function (it) {
        subRow.appendChild(btn("sub", it[0], function () { run(api("/api/units/batch", { ids: ids, op: "remove", seconds: it[1] })); }));
      });
      bd.appendChild(subRow);
    }
    if (withTime.length && can("transferClearTime")) {
      bd.appendChild(el("div", "lbl", "Time"));
      bd.appendChild(actBtn("t-red", "Clear time on " + withTime.length + " units", "They all lock", function () {
        ask("Clear time on " + withTime.map(function (u) { return u.name; }).join(", ") + "?",
          "Their remaining time is lost and they lock right away.", "Yes, clear", true,
          function () { return api("/api/units/batch", { ids: withTime.map(function (u) { return u.id; }), op: "clear" }); });
      }, false));
    }
    controlButtons(bd, ids, units);
    if (!online.length && can("owner")) {
      bd.appendChild(el("div", "lbl", "Offline"));
      bd.appendChild(actBtn("t-slate", "Remove from list", "Their history is kept", function () {
        ask("Remove " + units.length + " offline units from the list?", "Session and coin history are kept. They come back when they go online again.", "Yes, remove", true,
          function () { return api("/api/units/remove-offline", { ids: ids }); });
      }, false));
    } else if (online.length < units.length) {
      bd.appendChild(el("p", "hint-box", "Some selected units are offline. Remote control skips them."));
    }
    bd.appendChild(btn("ghost wide-btn", "Done, back to one unit", function () { picked = []; pickMode = false; render(); }));
  }

  // Phones (see auth.js) only get the buttons their permissions allow;
  // the server checks again on every request.
  function can(need) {
    var me = window.SlotifyMe;
    if (!me || !me.phone) return true;
    if (need === "owner") return false;
    return !!(me.permissions && me.permissions[need]);
  }

  function api(path, body) {
    return fetch(path, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" },
      body: JSON.stringify(body || {})
    }).then(function (r) {
      if (r.status === 403) return { ok: false, message: "Not allowed from this phone." };
      if (r.status === 401) { if (window.SlotifyRecheck) window.SlotifyRecheck(); return { ok: false, message: "Signed out. Sign in again." }; }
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
      .catch(function (e) { toast(false, "Couldn't reach the server (" + e.message + ")."); })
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
    var big = el("div", "big num", running ? hms(u.remainingSeconds) : u.state === "coin" ? "Inserting coins" : st[0]);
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
      bd.appendChild(el("p", "hint-box", "This unit is offline. Turn the PC or tablet on to use these buttons."));
      if (can("owner")) bd.appendChild(actBtn("t-slate", "Remove from list", "Session and coin history are kept", function () {
        ask("Remove " + u.name + " from the list?", "Session and coin history are kept. It comes back when it goes online again.", "Yes, remove", true,
          function () { return api("/api/units/remove-offline", { ids: [id] }); });
      }, false));
      return;
    }
    if (can("addRemoveTime")) {
    bd.appendChild(el("div", "lbl", "Add time"));
    bd.appendChild(actionRow(id, "add", [["+15m", 900], ["+30m", 1800], ["+1h", 3600, "pri"], ["+2h", 7200]], "add"));
    bd.appendChild(el("div", "lbl", "Remove time"));
    bd.appendChild(actionRow(id, "sub", [["−30m", 1800], ["−1h", 3600], ["−2h", 7200]], "remove"));

    var custom = el("div", "custom");
    var amount = el("input", "inp num");
    amount.type = "number"; amount.min = "1"; amount.value = "45"; amount.inputMode = "numeric";
    amount.setAttribute("aria-label", "Amount of time"); amount.autocomplete = "off";
    var unit = el("select", "inp");
    unit.setAttribute("aria-label", "Time unit");
    [["min", "min"], ["hr", "hr"]].forEach(function (o) { var op = el("option", null, o[1]); op.value = o[0]; unit.appendChild(op); });
    function secs() { var n = parseFloat(amount.value); return isFinite(n) ? Math.ceil(n * (unit.value === "hr" ? 3600 : 60)) : 0; }
    custom.appendChild(amount); custom.appendChild(unit);
    custom.appendChild(btn("add", "Add", function () { run(api("/api/units/" + encodeURIComponent(id) + "/add", { seconds: secs() })); }));
    custom.appendChild(btn("sub", "Remove", function () { run(api("/api/units/" + encodeURIComponent(id) + "/remove", { seconds: secs() })); }));
    bd.appendChild(custom);
    }

    if (can("transferClearTime")) {
    bd.appendChild(el("div", "lbl", "Time"));
    var isPc = u.type === "pc";
    var canMove = isPc && (u.state === "use" || u.state === "low");
    bd.appendChild(actBtn("t-amber", "Transfer time",
      !isPc ? "PCs only" : canMove ? "Pick the PC that gets it" : "No time to transfer",
      function () { sheetMode = "transfer"; transferPick = null; sheetKey = ""; render(); }, !canMove));
    var hasTime = u.state === "use" || u.state === "low";
    bd.appendChild(actBtn("t-red", "Clear time", "The unit locks",
      function () { sheetMode = "clear"; sheetKey = ""; render(); }, !hasTime));
    }
    controlButtons(bd, [id], [u]);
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
    box.appendChild(el("b", null, "Clear time on " + u.name + "?"));
    box.appendChild(el("p", null, hms(u.remainingSeconds) + " left will be lost and the unit locks right away."));
    var row = el("div", "confirm-row");
    row.appendChild(btn("ghost", "Cancel", function () { sheetMode = "actions"; sheetKey = ""; render(); }));
    row.appendChild(btn("danger fill", "Yes, clear", function () {
      run(api("/api/units/" + encodeURIComponent(u.id) + "/clear"), function () { sheetMode = "actions"; });
    }));
    box.appendChild(row);
    bd.appendChild(box);
  }

  function buildTransfer(bd, u) {
    var flow = el("div", "xflow");
    var a = el("div", "end"); a.appendChild(el("b", null, u.name)); a.appendChild(el("span", "num", hms(u.remainingSeconds)));
    var arrow = el("div", "arrow", "⇄"); arrow.setAttribute("aria-hidden", "true");
    var b = el("div", "end"); b.appendChild(el("b", "pick", transferPick || "?")); b.appendChild(el("span", null, "locked"));
    flow.appendChild(a); flow.appendChild(arrow); flow.appendChild(b);
    bd.appendChild(flow);

    var list = el("div", "opts");
    list.appendChild(el("div", "muted", "Loading…"));
    bd.appendChild(list);

    var row = el("div", "confirm-row");
    row.appendChild(btn("ghost", "Cancel", function () { sheetMode = "actions"; sheetKey = ""; render(); }));
    var go = btn("pri", transferPick ? "Transfer to " + transferPick : "Pick a PC first", function () {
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
      if (ok.length) list.appendChild(el("div", "lbl", "Can receive"));
      ok.forEach(function (o) { list.appendChild(option(o, true)); });
      if (no.length) list.appendChild(el("div", "lbl", "Can't receive"));
      no.forEach(function (o) { list.appendChild(option(o, false)); });
    }).catch(function () { list.textContent = "Couldn't load the list."; });

    function option(o, allowed) {
      var b = el("button", "opt" + (allowed ? "" : " no") + (o.id === transferPick ? " on" : ""));
      b.type = "button";
      b.disabled = !allowed;
      b.setAttribute("aria-pressed", o.id === transferPick ? "true" : "false");
      var dev = el("span", "dev"); dev.appendChild(icon("i-pc")); b.appendChild(dev);
      b.appendChild(el("b", null, o.name));
      b.appendChild(el("span", "r", allowed ? "Free" : o.reason));
      if (allowed) b.addEventListener("click", function () { transferPick = o.id; sheetKey = ""; render(); });
      return b;
    }
  }

  function renderSheet(units) {
    var sheet = $("sheet");
    // Batch mode: 2+ units picked with Ctrl/Shift-click or "Select multiple".
    picked = picked.filter(function (id) { return units.some(function (x) { return x.id === id; }); });
    if (picked.length > 1) {
      var many = units.filter(function (x) { return picked.indexOf(x.id) >= 0; });
      var mkey = ["multi", picked.join(","), many.map(function (x) { return x.state; }).join(","), sheetMode, busy].join("|");
      if (mkey === sheetKey) return;
      sheetKey = mkey;
      sheet.textContent = "";
      var mh = el("div", "head head-multi");
      var mi = el("div");
      mi.appendChild(el("h2", null, many.length + " units selected"));
      mi.appendChild(el("div", "meta", many.map(function (x) { return x.name; }).join(", ")));
      mh.appendChild(mi);
      sheet.appendChild(mh);
      var mbd = el("div", "bd");
      if (sheetMode === "confirm" && pending) buildConfirm(mbd); else { sheetMode = "actions"; buildMulti(mbd, many); }
      sheet.appendChild(mbd);
      return;
    }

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
      sheet.appendChild(el("div", "none", "Pick a unit to see its details and actions."));
      return;
    }
    sheet.appendChild(sheetHead(u));
    var bd = el("div", "bd");
    if (sheetMode === "confirm" && pending) buildConfirm(bd);
    else if (sheetMode === "clear" && (u.state === "use" || u.state === "low")) buildClear(bd, u);
    else if (sheetMode === "transfer" && u.type === "pc" && (u.state === "use" || u.state === "low")) buildTransfer(bd, u);
    else { sheetMode = "actions"; buildActions(bd, u); }
    sheet.appendChild(bd);
  }

  function render() {
    if (!last) return;
    var s = last, k = s.kpis, units = s.units;

    // Header + sidebar status
    $("greeting").textContent = greeting();
    $("subline").textContent = dateFmt.format(new Date()) + ", " + k.inUse + " of " + k.total + " units in use";
    $("version").textContent = "Server v" + s.server.version;
    $("serverState").textContent = s.server.brokerConnected ? "Server online" : "Broker offline";
    $("liveDot").className = s.server.brokerConnected ? "live" : "dot-off";
    var me = window.SlotifyMe;
    $("serverMeta").textContent = me && me.phone && me.device
      ? "Signed in as " + me.device
      : (s.server.lanIp || "") + (s.server.backup ? "  ·  Backup: " + s.server.backup : "");
    $("coinText").textContent = s.server.coinBox === "online" ? "Coin box online"
      : s.server.coinBox === "offline" ? "Coin box offline" : "No coin box";
    var cp = $("closingPill");
    cp.hidden = !s.server.closesAt;
    cp.textContent = s.server.closedNow ? "Closed: coins off" : "Closes " + (s.server.closesAt || "");
    cp.className = "pill" + (s.server.closedNow ? " pill-warn" : "");
    $("reconnectBtn").hidden = s.server.brokerConnected || !can("owner");
    $("idleBtn").hidden = !can("powerPc");
    $("idleBtn").disabled = !s.idlePcs || busy;
    $("idleBtn").textContent = "⏻ Shut down idle PCs" + (s.idlePcs ? " (" + s.idlePcs + ")" : "");
    showNewActivity(s.activity);

    // KPIs
    $("kSales").textContent = peso.format(k.salesTodayPesos);
    $("kSalesSub").textContent = k.lastCoinStation ? "Last coin: " + k.lastCoinStation + ", " + ago(k.lastCoinAtUtc) : "No coins yet today";
    $("kUse").textContent = String(k.inUse);
    $("kUse").appendChild(el("small", null, " / " + k.total));
    $("mUse").style.width = (k.total ? k.inUse / k.total * 100 : 0) + "%";
    $("mFree").style.width = (k.total ? k.free / k.total * 100 : 0) + "%";
    $("kUseSub").textContent = k.free + " free, " + k.offline + " offline";
    $("kDrops").textContent = String(k.coinDropsToday);
    $("kDropsSub").textContent = "from the coin box";
    $("kLow").textContent = String(k.lowTime);
    var low = units.filter(function (u) { return u.state === "low"; }).map(function (u) { return u.name; });
    $("kLowSub").textContent = low.length ? low.slice(0, 3).join(", ") : "under 5 min left";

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
      e.appendChild(el("b", null, "No units connected yet"));
      e.appendChild(document.createTextNode("Open the Slotify client on your PCs and tablets. They show up here once connected."));
      grid.appendChild(e);
    } else if (shown.length === 0) {
      grid.appendChild(el("div", "empty", "No units match this filter."));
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

  // ---------- Header: several units, idle PCs, reconnect ----------

  function confirmModal(title, text, okLabel) {
    var d = $("confirmDlg");
    $("confirmTitle").textContent = title;
    $("confirmText").textContent = text;
    $("confirmOk").textContent = okLabel;
    return new Promise(function (resolve) {
      d.addEventListener("close", function onClose() { d.removeEventListener("close", onClose); resolve(d.returnValue === "yes"); });
      d.returnValue = "";
      d.showModal();
    });
  }

  $("pickBtn").addEventListener("click", function () {
    pickMode = !pickMode;
    if (!pickMode && picked.length < 2) picked = [];
    this.setAttribute("aria-pressed", pickMode ? "true" : "false");
    this.textContent = pickMode ? "Selecting… (tap units)" : "Select multiple";
    sheetKey = ""; render();
  });

  $("idleBtn").addEventListener("click", function () {
    var n = last ? last.idlePcs : 0;
    confirmModal("Shut down " + n + " locked PCs?",
      "Every online PC with no time turns off in 5 seconds. Tablets, phones and PCs with time are skipped.",
      "Yes, shut down").then(function (yes) {
      if (yes) run(api("/api/units/shutdown-idle"));
    });
  });

  $("reconnectBtn").addEventListener("click", function () {
    var b = this; b.disabled = true;
    api("/api/reconnect").then(function (res) { toast(res.ok, res.message); })
      .catch(function (e) { toast(false, e.message); })
      .then(function () { b.disabled = false; });
  });

  // New items in the host's activity list (command acks, auto shutdowns,
  // backups) show as a toast; the first snapshot only sets the baseline.
  var lastActivityId = null;
  function showNewActivity(items) {
    if (!items || !items.length) { if (lastActivityId === null) lastActivityId = 0; return; }
    var newest = items[items.length - 1];
    if (lastActivityId === null) { lastActivityId = newest.id; return; }
    var fresh = items.filter(function (a) { return a.id > lastActivityId; });
    lastActivityId = newest.id;
    if (fresh.length) { var a = fresh[fresh.length - 1]; toast(a.ok, a.message); }
  }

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
    es.onerror = function () {
      $("banner").classList.add("on");
      // A phone whose session ended goes back to the sign-in page.
      if (window.SlotifyRecheck) window.SlotifyRecheck();
    };
  }
  // auth.js first learns who is signed in (owner or a phone, and its rights).
  (window.SlotifyReady || Promise.resolve()).then(connect);
})();
