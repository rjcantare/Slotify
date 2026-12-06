// Slotify web panel: "Rates" page. Times are edited in minutes; the server
// stores seconds and runs the same RateService validation as the window.
(function () {
  "use strict";

  var DENOMS = ["1", "5", "10", "20"];
  var saved = null, draft = null, dev = "pc";

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }
  function clone(o) { return JSON.parse(JSON.stringify(o)); }
  function toMin(sec) { return Math.round(sec / 60 * 100) / 100; }
  function toSec(min) { return Math.round(parseFloat(min) * 60); }
  function dur(sec) {
    if (!sec) return "kulang pa";
    var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60), s = sec % 60;
    var out = h ? h + " hr" + (m ? " " + m + " min" : "") : m + " min";
    return s ? out + " " + s + "s" : out;
  }
  function dirty() { return saved && JSON.stringify(saved) !== JSON.stringify(draft); }

  // Same math as InsertCoinRateRule.CalculateSeconds on the server.
  function calc(rule, pesos) {
    if (pesos <= 0 || pesos < rule.starterMaxPesos) return 0;
    if (pesos === rule.starterMaxPesos) return rule.starterSeconds;
    if (pesos < rule.normalizedFromPesos) return rule.starterSeconds + (pesos - rule.starterMaxPesos) * rule.perPesoSeconds;
    return pesos * rule.perPesoSeconds;
  }

  function paintTabs() {
    Array.prototype.forEach.call($("ratesTabs").children, function (b) {
      var on = b.dataset.dev === dev;
      b.classList.toggle("on", on);
      b.setAttribute("aria-selected", on ? "true" : "false");
      if (draft) $("tabSub-" + b.dataset.dev).textContent = "₱1 = " + toMin(draft[b.dataset.dev].rule.perPesoSeconds) + " min";
    });
  }

  function paintFields() {
    var r = draft[dev].rule;
    document.querySelectorAll("#view-rates input[data-k]").forEach(function (inp) {
      var k = inp.dataset.k;
      inp.value = k.indexOf("Seconds") > 0 ? toMin(r[k]) : r[k];
    });
    var box = $("denoms");
    box.textContent = "";
    DENOMS.forEach(function (p) {
      var tile = el("label", "denom" + (p === "1" || p === "5" ? " silver" : ""));
      tile.appendChild(el("span", "c", "₱" + p));
      var inp = el("input", "inp num");
      inp.type = "number"; inp.min = "0.1"; inp.step = "any"; inp.inputMode = "decimal"; inp.autocomplete = "off";
      inp.setAttribute("aria-label", "Minuto para sa ₱" + p);
      inp.value = toMin(draft[dev].addTime[p]);
      inp.addEventListener("input", function () { draft[dev].addTime[p] = toSec(inp.value) || 0; changed(); });
      tile.appendChild(inp);
      tile.appendChild(el("span", "post", "min"));
      box.appendChild(tile);
    });
  }

  function paintPreview() {
    var r = draft[dev].rule, box = $("preview");
    box.textContent = "";
    var amounts = [r.starterMaxPesos - 1, r.starterMaxPesos, r.normalizedFromPesos, 20, 50]
      .filter(function (v, i, a) { return v > 0 && a.indexOf(v) === i; })
      .sort(function (a, b) { return a - b; });
    var max = calc(r, amounts[amounts.length - 1]) || 1;
    amounts.forEach(function (p) {
      var secs = calc(r, p);
      var row = el("div", "p");
      row.appendChild(el("span", "c", "₱" + p));
      var w = el("span", "w"), fill = el("i");
      fill.style.width = (secs / max * 100) + "%";
      w.appendChild(fill); row.appendChild(w);
      row.appendChild(el("b", secs ? null : "warn-text", dur(secs)));
      box.appendChild(row);
    });
  }

  function validate() {
    var errs = [];
    ["pc", "tab", "phn"].forEach(function (d) {
      var name = d === "pc" ? "PC" : d === "tab" ? "Tablet" : "Phone", r = draft[d].rule;
      if (!(r.starterMaxPesos > 0)) errs.push(name + ": lagyan ng minimum na hulog.");
      if (!(r.normalizedFromPesos > r.starterMaxPesos)) errs.push(name + ": ang normal rate ay dapat mas mataas sa minimum na hulog.");
      if (!(r.starterSeconds > 0) || !(r.perPesoSeconds > 0)) errs.push(name + ": lagyan ng oras na higit sa 0.");
      DENOMS.forEach(function (p) { if (!(draft[d].addTime[p] > 0)) errs.push(name + ": lagyan ng oras ang ₱" + p + "."); });
    });
    return errs;
  }

  function changed() {
    var errs = validate();
    $("ratesErr").hidden = errs.length === 0;
    $("ratesErr").textContent = errs.slice(0, 3).join(" ");
    $("ratesSave").disabled = !dirty() || errs.length > 0;
    $("ratesSub").textContent = dirty() ? "May hindi pa naka-save na pagbabago" : "Ilang minuto ang bawat piso";
    paintTabs();
    paintPreview();
  }

  document.querySelectorAll("#view-rates input[data-k]").forEach(function (inp) {
    inp.addEventListener("input", function () {
      var k = inp.dataset.k;
      draft[dev].rule[k] = k.indexOf("Seconds") > 0 ? (toSec(inp.value) || 0) : (parseInt(inp.value, 10) || 0);
      changed();
    });
  });
  Array.prototype.forEach.call($("ratesTabs").children, function (b) {
    b.addEventListener("click", function () { dev = b.dataset.dev; paintFields(); changed(); });
  });
  $("ratesReset").addEventListener("click", function () { draft = clone(saved); paintFields(); changed(); });
  $("ratesSave").addEventListener("click", function () {
    var btn = this;
    btn.disabled = true;
    btn.textContent = "Sine-save…";
    fetch("/api/rates", {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" },
      body: JSON.stringify(draft)
    }).then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); })
      .then(function (res) {
        if (res.ok) { saved = clone(draft); }
        $("ratesErr").hidden = res.ok;
        if (!res.ok) $("ratesErr").textContent = res.message;
        var t = $("toast");
        t.textContent = "";
        t.className = "toast on " + (res.ok ? "ok" : "err");
        t.appendChild(el("span", "ic", res.ok ? "✓" : "!"));
        t.appendChild(el("span", null, res.message));
        setTimeout(function () { t.className = "toast"; }, 6000);
      })
      .catch(function (e) { $("ratesErr").hidden = false; $("ratesErr").textContent = "Hindi na-save: " + e.message; })
      .then(function () { btn.textContent = "I-save ang rates"; changed(); });
  });

  // Don't lose edits by closing the tab by accident.
  window.addEventListener("beforeunload", function (e) { if (dirty()) { e.preventDefault(); e.returnValue = ""; } });

  function load() {
    if (dirty()) return; // keep the owner's unsaved edits
    fetch("/api/rates").then(function (r) { return r.json(); }).then(function (d) {
      if (d && d.ok === false) { $("ratesErr").hidden = false; $("ratesErr").textContent = d.message; return; }
      saved = d; draft = clone(d);
      paintFields(); changed();
    });
  }
  document.addEventListener("slotify:view", function (e) { if (e.detail === "rates") load(); });
})();
