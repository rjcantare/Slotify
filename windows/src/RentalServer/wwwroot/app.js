// Slotify web panel: live dashboard (Phase 2 step 2, read-only).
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
    b.addEventListener("click", function () { selected = u.id; render(); });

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

  function renderSheet(units) {
    var sheet = $("sheet");
    sheet.textContent = "";
    var u = units.filter(function (x) { return x.id === selected; })[0];
    if (!u) {
      sheet.appendChild(el("div", "none", "Pumili ng unit para makita ang detalye."));
      return;
    }
    var st = STATE[u.state] || STATE.off;
    var head = el("div", "head");
    var info = el("div");
    var h2 = el("h2", null, u.name + " ");
    h2.appendChild(el("span", "tag " + st[1], st[0]));
    info.appendChild(h2);
    var running = u.state === "use" || u.state === "low";
    info.appendChild(el("div", "big num", running ? hms(u.remainingSeconds) : st[0]));
    info.appendChild(el("div", "meta",
      (u.type === "pc" ? "PC" : u.type === "tab" ? "Tablet" : "Phone") +
      (u.appVersion ? ", client v" + u.appVersion : "")));
    head.appendChild(info);
    sheet.appendChild(head);

    var bd = el("div", "bd");
    bd.appendChild(el("div", "lbl", "Dagdag oras"));
    var row = el("div", "row");
    ["+15m", "+30m", "+1h", "+2h"].forEach(function (t) {
      var b = el("button", "btn add", t); b.type = "button"; b.disabled = true; row.appendChild(b);
    });
    bd.appendChild(row);
    bd.appendChild(el("p", "note-soon",
      "Sa ngayon, tingnan lang muna dito. Para mag-add, bawas, ilipat o i-clear ang oras, gamitin muna ang Slotify Server window. Darating dito ang mga button sa susunod na update."));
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
