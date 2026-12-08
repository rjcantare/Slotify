// Slotify web panel: page switching (#units / #coins) and the "Kita & barya" page.
// Station ids and names come from devices, so text goes in via textContent only.
(function () {
  "use strict";

  var SVG = "http://www.w3.org/2000/svg";
  var peso = new Intl.NumberFormat("en-PH", { style: "currency", currency: "PHP", maximumFractionDigits: 0 });
  var dayFmt = new Intl.DateTimeFormat("en-PH", { weekday: "long", month: "long", day: "numeric" });
  var KIND = {
    "starter": ["First coin", "t-amber"], "addtime": ["Add-time coin", "t-amber"], "coin": ["Coin box", "t-amber"],
    "admin-add": ["Admin, free", "t-violet"], "admin-remove": ["Admin, removed", "t-orange"]
  };
  var TYPE = { pc: ["PC", "t-amber"], tab: ["Tablet", "t-violet"], phn: ["Phone", "t-green"] };

  var data = null, day = null, timer = null;

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }
  function svg(tag, attrs, text) {
    var e = document.createElementNS(SVG, tag);
    Object.keys(attrs || {}).forEach(function (k) { e.setAttribute(k, attrs[k]); });
    if (text != null) e.textContent = text;
    return e;
  }
  function dur(sec) {
    sec = sec || 0;
    var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60);
    return h ? (m ? h + "h " + m + "m" : h + "h") : m + "m";
  }
  function iso(d) { return d.getFullYear() + "-" + String(d.getMonth() + 1).padStart(2, "0") + "-" + String(d.getDate()).padStart(2, "0"); }
  function hourLabel(h) { var a = h % 12 || 12; return a + (h < 12 ? " AM" : " PM"); }

  // ---------- Router ----------

  function show(view) {
    document.querySelectorAll("section.view").forEach(function (s) { s.hidden = s.id !== "view-" + view; });
    document.querySelectorAll(".nav a[data-view], .mnav a[data-view]").forEach(function (a) {
      var on = a.dataset.view === view;
      a.classList.toggle("on", on);
      if (on) a.setAttribute("aria-current", "page"); else a.removeAttribute("aria-current");
    });
    clearInterval(timer);
    if (view === "coins") { load(); timer = setInterval(function () { if (data && data.isToday) load(); }, 20000); }
    // Other pages (setup.js, …) listen for this and load their data.
    document.dispatchEvent(new CustomEvent("slotify:view", { detail: view }));
  }
  function route() {
    var v = location.hash.replace("#", "");
    var sec = document.getElementById("view-" + v);
    var ownerOnly = sec && sec.hasAttribute("data-owner") && document.documentElement.classList.contains("is-phone");
    show(sec && !ownerOnly ? v : "units");
  }
  window.addEventListener("hashchange", route);

  // ---------- Day picker ----------

  function setDay(d) {
    day = iso(d);
    $("dayPick").value = day;
    var today = iso(new Date()), y = new Date(); y.setDate(y.getDate() - 1);
    Array.prototype.forEach.call($("daySeg").children, function (c) {
      var target = new Date(); target.setDate(target.getDate() - Number(c.dataset.d));
      c.setAttribute("aria-pressed", iso(target) === day ? "true" : "false");
    });
    load();
  }
  Array.prototype.forEach.call($("daySeg").children, function (c) {
    function pick() { var d = new Date(); d.setDate(d.getDate() - Number(c.dataset.d)); setDay(d); }
    c.addEventListener("click", pick);
    c.addEventListener("keydown", function (ev) { if (ev.key === "Enter" || ev.key === " ") { ev.preventDefault(); pick(); } });
  });
  $("dayPick").max = iso(new Date());
  $("dayPick").addEventListener("change", function () {
    if (!this.value) return;
    var p = this.value.split("-");
    setDay(new Date(Number(p[0]), Number(p[1]) - 1, Number(p[2])));
  });
  $("coinSearch").addEventListener("input", function () { if (data) renderRows(); });

  function load() {
    var q = day ? "?date=" + encodeURIComponent(day) : "";
    fetch("/api/coins" + q).then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
      .then(function (d) { data = d; render(); })
      .catch(function () { $("coinsSub").textContent = "Couldn't load the data. Try again."; });
  }

  // ---------- Render ----------

  function render() {
    var d = data;
    var p = d.date.split("-"), date = new Date(Number(p[0]), Number(p[1]) - 1, Number(p[2]));
    $("coinsSub").textContent = dayFmt.format(date);
    $("cTotalLbl").textContent = d.isToday ? "Total today" : "Total for this day";
    $("cTotal").textContent = peso.format(d.totalPesos);
    var prevTotal = d.previousDayPesosByHour.reduce(function (a, b) { return a + b; }, 0);
    var sub = d.coinDrops + " coin drops";
    if (prevTotal > 0 || d.totalPesos > 0) {
      var diff = d.totalPesos - prevTotal;
      sub += ", " + (diff >= 0 ? "▲ " : "▼ ") + peso.format(Math.abs(diff)) + " vs the day before";
    }
    $("cTotalSub").textContent = sub;

    var hours = d.pesosByHour, peak = -1;
    hours.forEach(function (v, i) { if (v > 0 && (peak < 0 || v > hours[peak])) peak = i; });
    $("cPeak").textContent = peak < 0 ? "—" : hourLabel(peak);
    $("cPeakSub").textContent = peak < 0 ? "no coins yet" : peso.format(hours[peak]) + " in one hour";

    var top = d.units[0];
    $("cTop").textContent = top ? top.name : "—";
    $("cTopSub").textContent = top ? peso.format(top.pesos) + ", " + dur(top.seconds) : "no coins yet";

    $("cAdminFree").textContent = dur(d.adminFreeSeconds);
    $("cAdminFreeSub").textContent = d.adminFreeCount ? d.adminFreeCount + " times, not counted as sales" : "not counted as sales";

    $("legNow").textContent = d.isToday ? "Today" : "This day";
    $("legPrev").textContent = d.isToday ? "Yesterday" : "Day before";
    renderChart(d);
    renderSplit(d);
    renderRows();
  }

  function renderChart(d) {
    var area = $("area");
    area.textContent = "";
    var W = 640, H = 230, P = 44, now = new Date();
    var lastHour = d.isToday ? now.getHours() : 23;
    var cur = d.pesosByHour, prev = d.previousDayPesosByHour;
    var max = Math.max.apply(null, cur.concat(prev).concat([10]));
    var step = Math.ceil(max / 4 / 10) * 10 || 10, top = step * 4;
    function X(i) { return P + i * (W - P - 16) / 23; }
    function Y(v) { return H - 28 - v / top * (H - 52); }
    var defs = svg("defs");
    var grad = svg("linearGradient", { id: "ag", x1: "0", x2: "0", y1: "0", y2: "1" });
    grad.appendChild(svg("stop", { offset: "0", "stop-color": "#E0A528", "stop-opacity": ".45" }));
    grad.appendChild(svg("stop", { offset: "1", "stop-color": "#E0A528", "stop-opacity": "0" }));
    defs.appendChild(grad); area.appendChild(defs);
    for (var k = 0; k <= 4; k++) {
      area.appendChild(svg("line", { x1: P, x2: W - 16, y1: Y(k * step), y2: Y(k * step), class: "grid-line" }));
      area.appendChild(svg("text", { x: P - 6, y: Y(k * step) + 4, "text-anchor": "end", class: "axis" }, "₱" + k * step));
    }
    for (var h = 0; h < 24; h += 3) area.appendChild(svg("text", { x: X(h), y: H - 8, "text-anchor": "middle", class: "axis" }, hourLabel(h).replace(" ", "")));
    function path(a, n) { var s = ""; for (var i = 0; i <= n; i++) s += (i ? "L" : "M") + X(i).toFixed(1) + " " + Y(a[i]).toFixed(1); return s; }
    area.appendChild(svg("path", { d: path(prev, 23), class: "line-prev" }));
    area.appendChild(svg("path", { d: path(cur, lastHour) + " L" + X(lastHour) + " " + Y(0) + " L" + X(0) + " " + Y(0) + "Z", fill: "url(#ag)" }));
    area.appendChild(svg("path", { d: path(cur, lastHour), class: "line-now" }));
    var peak = -1; cur.forEach(function (v, i) { if (v > 0 && (peak < 0 || v > cur[peak])) peak = i; });
    if (peak >= 0) {
      area.appendChild(svg("circle", { cx: X(peak), cy: Y(cur[peak]), r: 4, class: "dot-peak" }));
      area.appendChild(svg("text", { x: X(peak), y: Y(cur[peak]) - 10, "text-anchor": "middle", class: "peak-label" }, peso.format(cur[peak])));
    }
  }

  function renderSplit(d) {
    var split = $("split");
    split.textContent = "";
    var types = ["pc", "tab", "phn"], total = d.totalPesos;
    var bar = el("div", "split-bar");
    types.forEach(function (t) {
      var v = d.pesosByType[t] || 0;
      if (!v || !total) return;
      var seg = el("i", "seg-" + t);
      seg.style.width = (v / total * 100) + "%";
      bar.appendChild(seg);
    });
    split.appendChild(bar);
    var legend = el("div", "split-legend");
    types.forEach(function (t) {
      var row = el("div");
      row.appendChild(el("span", "tag " + TYPE[t][1], TYPE[t][0]));
      row.appendChild(el("b", "num", peso.format(d.pesosByType[t] || 0)));
      legend.appendChild(row);
    });
    split.appendChild(legend);

    var body = $("perUnit");
    body.textContent = "";
    var maxPesos = d.units.length ? d.units[0].pesos : 1;
    d.units.slice(0, 6).forEach(function (u) {
      var tr = el("tr");
      tr.appendChild(el("td", "u-name", u.name));
      var td = el("td"), track = el("div", "track"), fill = el("div", "fill fill-" + u.type);
      fill.style.width = (maxPesos ? u.pesos / maxPesos * 100 : 0) + "%";
      track.appendChild(fill); td.appendChild(track); tr.appendChild(td);
      tr.appendChild(el("td", "r num", peso.format(u.pesos)));
      body.appendChild(tr);
    });
  }

  function renderRows() {
    var q = $("coinSearch").value.trim().toLowerCase().replace("₱", "");
    var rows = data.entries.filter(function (e) {
      if (!q) return true;
      return e.stationId.toLowerCase().indexOf(q) >= 0 || String(e.pesos || "") === q;
    });
    var body = $("coinRows");
    body.textContent = "";
    rows.slice(0, 300).forEach(function (e) {
      var k = KIND[e.kind] || KIND.coin;
      var tr = el("tr");
      tr.appendChild(el("td", "num muted", e.time));
      var unit = el("td"); unit.appendChild(el("b", null, e.stationId)); tr.appendChild(unit);
      var src = el("td"); src.appendChild(el("span", "tag " + k[1], k[0])); tr.appendChild(src);
      tr.appendChild(el("td", "r num", e.pesos ? peso.format(e.pesos) : "—"));
      var added = e.belowMinimum ? "Below minimum"
        : e.seconds ? (e.kind === "admin-remove" ? "−" : "") + dur(e.seconds) : "—";
      tr.appendChild(el("td", "r num" + (e.belowMinimum ? " warn-text" : ""), added));
      body.appendChild(tr);
    });
    $("coinEmpty").hidden = rows.length > 0;
  }

  setDay(new Date());
  // Run after every page script has loaded, so their listeners see the first view.
  window.addEventListener("load", route);
})();
